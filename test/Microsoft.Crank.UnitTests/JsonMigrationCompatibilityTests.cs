// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Crank.Agent;
using Microsoft.Crank.Agent.Controllers;
using Microsoft.Crank.Controller.Serializers;
using Microsoft.Crank.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Repository;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class JsonMigrationCompatibilityTests
    {
        [Theory]
        [InlineData("123", "123")]
        [InlineData("true", "True")]
        [InlineData("false", "False")]
        [InlineData("1.25", "1.25")]
        public async Task YamlScalarsPopulateEnvironmentStrings(string input, string expected)
        {
            var filename = Path.Combine(Path.GetTempPath(), $"crank-json-compat-{Guid.NewGuid():N}.yml");
            try
            {
                await File.WriteAllTextAsync(filename, $$"""
                    jobs:
                      app:
                        environmentVariables:
                          TEST_VALUE: {{input}}
                    scenarios:
                      test:
                        app: { job: app }
                    profiles:
                      local:
                        agents:
                          app: {}
                    """);
                var configuration = await Controller.Program.BuildConfigurationAsync(
                    [filename], "test", [], [], null, ["local"], [], 1);

                Assert.Equal(expected, configuration.Jobs["app"].EnvironmentVariables["TEST_VALUE"]);
            }
            finally
            {
                File.Delete(filename);
            }
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("[]")]
        public void StringConversionsRejectNonScalarValues(string json)
        {
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<string>(json,
                Options(typeof(Controller.Program), "JsonOptions")));
        }

        [Fact]
        public void StringConversionsPreserveNull()
        {
            Assert.Null(JsonSerializer.Deserialize<string>("null", Options(typeof(Controller.Program), "JsonOptions")));
        }

        [Theory]
        [InlineData(typeof(Controller.Program))]
        [InlineData(typeof(PullRequestBot.Program))]
        [InlineData(typeof(RegressionBot.Program))]
        public void TemplateLookupPrefersExactKeysIncludingNull(Type program)
        {
            var method = program.GetMethod("GetPropertyValueIgnoreCase", BindingFlags.Static | BindingFlags.NonPublic);
            var variables = JsonNode.Parse("""{"value":1,"Value":2,"NULL":3,"null":null}""");

            Assert.Equal(2, Assert.IsAssignableFrom<JsonNode>(method.Invoke(null, [variables, "Value"])).GetValue<int>());
            Assert.Null(method.Invoke(null, [variables, "null"]));
            Assert.Equal(1, Assert.IsAssignableFrom<JsonNode>(method.Invoke(null, [variables, "VALUE"])).GetValue<int>());
        }

        [Theory]
        [InlineData("Repository")]
        [InlineData("BranchOrCommit")]
        [InlineData("DestinationFolder")]
        public void SourceChangesInvalidateCacheKeys(string property)
        {
            var job = new Job();
            var source = new Source { Repository = "repo", BranchOrCommit = "main", DestinationFolder = "src" };
            job.Sources["app"] = source;
            var hash = typeof(Controller.Program).GetMethod("HashKeyData", BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(typeof(BuildKeyData));
            var agentOptions = Options(typeof(Startup), "JsonOptions");
            var originalKey = hash.Invoke(null, [job.GetBuildKeyData()]);
            var originalSettings = JsonSerializer.Serialize(job.GetBuildKeyData(), agentOptions);

            typeof(Source).GetProperty(property).SetValue(source, "changed");

            Assert.NotEqual(originalKey, hash.Invoke(null, [job.GetBuildKeyData()]));
            Assert.NotEqual(originalSettings, JsonSerializer.Serialize(job.GetBuildKeyData(), agentOptions));
        }

        [Fact]
        public async Task StoredResultsPreserveCamelCasedKeys()
        {
            string requestBody = null;
            using var host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web =>
                {
                    web.UseKestrel().UseUrls("http://127.0.0.1:0");
                    web.Configure(app => app.Run(async context =>
                    {
                        using var reader = new StreamReader(context.Request.Body);
                        requestBody = await reader.ReadToEndAsync();
                    }));
                }).Build();
            await host.StartAsync();
            try
            {
                var results = new JobResults();
                results.Jobs["LoadJob"] = new Models.JobResult();
                results.Jobs["LoadJob"].Results["RequestsPerSecond"] = 42;
                results.Jobs["LoadJob"].Results["NaN"] = double.NaN;

                await JobSerializer.WriteJobResultsToEsAsync(results, Address(host), "index", "session", "scenario", "");
                using var document = JsonDocument.Parse(requestBody);
                var metrics = document.RootElement.GetProperty("document").GetProperty("jobs")
                    .GetProperty("loadJob").GetProperty("results");
                Assert.Equal(42, metrics.GetProperty("requestsPerSecond").GetInt32());
                Assert.Equal("NaN", metrics.GetProperty("naN").GetString());

                using var fileOutput = JsonDocument.Parse(JsonSerializer.Serialize(results,
                    Options(typeof(Controller.Program), "CamelCaseIndentedJsonOptions")));
                Assert.Equal(42, fileOutput.RootElement.GetProperty("jobs").GetProperty("loadJob")
                    .GetProperty("results").GetProperty("requestsPerSecond").GetInt32());
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Theory]
        [InlineData(double.NaN, "NaN")]
        [InlineData(double.PositiveInfinity, "Infinity")]
        [InlineData(double.NegativeInfinity, "-Infinity")]
        public async Task AgentReturnsNonFiniteMeasurements(double value, string expected)
        {
            var repository = new InMemoryJobRepository();
            var job = repository.Add(new Job());
            job.Measurements.Enqueue(new Measurement { Name = "special", Value = value });
            using var host = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders())
                .ConfigureWebHost(web =>
                {
                    web.UseKestrel().UseUrls("http://127.0.0.1:0");
                    web.ConfigureServices(services =>
                    {
                        new Startup().ConfigureServices(services);
                        services.AddSingleton<IJobRepository>(repository);
                        services.AddControllers().AddApplicationPart(typeof(JobsController).Assembly);
                    });
                    web.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints => endpoints.MapControllers());
                    });
                }).Build();
            await host.StartAsync();
            try
            {
                using var client = new HttpClient();
                using var response = await client.GetAsync($"{Address(host)}/jobs/{job.Id}");
                Assert.True(response.IsSuccessStatusCode);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(expected, document.RootElement.GetProperty("measurements")[0].GetProperty("value").GetString());

                foreach (var options in new[]
                {
                    Options(typeof(Controller.Program), "JsonOptions"),
                    Options(typeof(Startup), "JsonOptions"),
                    Options(typeof(Controller.JobConnection), "JsonOptions")
                })
                {
                    using var payload = JsonDocument.Parse(JsonSerializer.Serialize(job, options));
                    Assert.Equal(expected, payload.RootElement.GetProperty("Measurements")[0].GetProperty("Value").GetString());
                }
            }
            finally
            {
                await host.StopAsync();
            }
        }

        private static JsonSerializerOptions Options(Type type, string field) =>
            (JsonSerializerOptions)type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        private static string Address(IHost host) =>
            host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
    }
}
