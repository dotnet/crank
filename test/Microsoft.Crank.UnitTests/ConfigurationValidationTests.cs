// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class ConfigurationValidationTests
    {
        [Fact]
        public async Task ControllerAcceptsTypedCommandLineOverrides()
        {
            var filename = Path.Combine(Path.GetTempPath(), $"crank-config-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(filename, """
                    {
                        "jobs": {
                            "app": {
                                "dumpType": "Full",
                                "commands": { "before": [{ "scriptType": "bash", "script": "echo test" }] }
                            }
                        },
                        "scenarios": { "test": { "app": { "job": "app" } } },
                        "profiles": { "local": { "agents": { "app": {} } } }
                    }
                    """);

                var configuration = await Controller.Program.BuildConfigurationAsync(
                    [filename], "test", [],
                    new Dictionary<string, string>
                    {
                        ["app.port"] = "8080",
                        ["app.waitForExit"] = "True",
                        ["app.options.collectCounters"] = "false"
                    },
                    new JsonObject(), ["local"], [], 1);

                Assert.Equal(8080, configuration.Jobs["app"].Port);
                Assert.True(configuration.Jobs["app"].WaitForExit);
                Assert.False(configuration.Jobs["app"].Options.CollectCounters);
                Assert.Equal(Models.DumpTypeOption.Full, configuration.Jobs["app"].DumpType);
                Assert.Equal(Models.ScriptType.Bash, configuration.Jobs["app"].Commands["before"][0].ScriptType);
            }
            finally
            {
                File.Delete(filename);
            }
        }

        [Fact]
        public async Task RegressionBotAcceptsNamedThresholdUnits()
        {
            var filename = Path.Combine(Path.GetTempPath(), $"crank-config-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(filename, """
                    {
                        "sources": [{
                            "rules": [{ "owners": ["rule-owner"] }],
                            "regressions": {
                                "labels": ["performance"],
                                "owners": ["source-owner"],
                                "probes": [{ "path": "jobs.load.results.rps", "unit": "Percent" }]
                            }
                        }]
                    }
                    """);

                var configuration = await RegressionBot.Program.LoadConfigurationAsync(filename);

                var source = configuration.Sources[0];
                Assert.Equal(RegressionBot.ThresholdUnits.Percent, source.Regressions.Probes[0].Unit);
                Assert.Equal(["rule-owner"], source.Rules[0].Owners);
                Assert.Equal(["performance"], source.Regressions.Labels);
                Assert.Equal(["source-owner"], source.Regressions.Owners);
            }
            finally
            {
                File.Delete(filename);
            }
        }

        [Fact]
        public async Task PullRequestBotPreservesNestedVariableDefaults()
        {
            var filename = Path.Combine(Path.GetTempPath(), $"crank-config-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(filename, """
                    {
                        "variables": {
                            "settings": { "inherited": "default", "overridden": "old" }
                        },
                        "benchmarks": {
                            "test": {
                                "variables": { "settings": { "overridden": "new" } }
                            }
                        }
                    }
                    """);

                var configuration = await PullRequestBot.Program.LoadConfigurationAsync(filename);
                var settings = Assert.IsType<JsonObject>(configuration.Benchmarks["test"].Variables["settings"]);

                Assert.Equal("default", settings["inherited"]?.GetValue<string>());
                Assert.Equal("new", settings["overridden"]?.GetValue<string>());
            }
            finally
            {
                File.Delete(filename);
            }
        }

        [Fact]
        public void ControllerVariableMergingPreservesCaseDistinctKeysAndExplicitNulls()
        {
            var merged = Controller.Program.MergeVariables(
                JsonNode.Parse("""{ "value": 1, "Value": 2, "settings": { "inherited": true } }"""),
                JsonNode.Parse("""{ "value": null, "settings": { "local": true } }"""));

            Assert.Null(merged["value"]);
            Assert.Equal(2, merged["Value"].GetValue<int>());
            Assert.True(merged["settings"]["inherited"].GetValue<bool>());
            Assert.True(merged["settings"]["local"].GetValue<bool>());
        }

        [Theory]
        [InlineData("controller", "jobs: {}\n", "jobs: invalid\n", "/jobs")]
        [InlineData("pull-request", "benchmarks: {}\n", "benchmarks: invalid\n", "/benchmarks")]
        [InlineData("regression", "sources: []\n", "sources: invalid\n", "/sources")]
        public async Task YamlConfigurationsAreValidated(string application, string valid, string invalid, string errorLocation)
        {
            var filename = Path.Combine(Path.GetTempPath(), $"crank-schema-{Guid.NewGuid():N}.yml");

            try
            {
                await File.WriteAllTextAsync(filename, valid);
                await LoadConfiguration(application, filename);

                await File.WriteAllTextAsync(filename, invalid);
                var exception = await Record.ExceptionAsync(() => LoadConfiguration(application, filename));

                Assert.NotNull(exception);
                Assert.Contains("Invalid configuration file", exception.Message);
                Assert.Contains(errorLocation, exception.Message);
                Assert.Contains("type", exception.Message);
                Assert.Contains("Debug file created", exception.Message);
            }
            finally
            {
                File.Delete(filename);
            }
        }

        private static async Task LoadConfiguration(string application, string filename)
        {
            switch (application)
            {
                case "controller":
                    await Controller.Program.LoadConfigurationAsync(filename);
                    break;
                case "pull-request":
                    await PullRequestBot.Program.LoadConfigurationAsync(filename);
                    break;
                case "regression":
                    await RegressionBot.Program.LoadConfigurationAsync(filename);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(application));
            }
        }
    }
}
