using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Fluid;
using Fluid.Values;
using Microsoft.Crank.RegressionBot.Models;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Crank.RegressionBot.Tests
{
    public class TemplateTests
    {
        static TemplateTests()
        {
            TemplateOptions.Default.MemberAccessStrategy.Register<BenchmarksResult>();
            TemplateOptions.Default.MemberAccessStrategy.Register<DependencyChange>();
            TemplateOptions.Default.MemberAccessStrategy.Register<Report>();
            TemplateOptions.Default.MemberAccessStrategy.Register<Regression>();
            TemplateOptions.Default.MemberAccessStrategy.Register<JsonObject, object>((obj, name) => obj[name]);
            TemplateOptions.Default.ValueConverters.Add(x => x is JsonObject o ? new ObjectValue(o) : null);
            TemplateOptions.Default.ValueConverters.Add(x => x is JsonValue v ? GetJsonValue(v) : null);
        }

        private readonly ITestOutputHelper _output;

        public TemplateTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static object GetJsonValue(JsonValue value)
        {
            using var document = JsonDocument.Parse(value.ToJsonString());
            var element = document.RootElement;

            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number when element.TryGetInt64(out var number) => number,
                JsonValueKind.Number => element.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }

        [Theory]
        [InlineData("assets/regressions1.json", "assets/template1.fluid")]
        [InlineData("assets/regressions2.json", "assets/template1.fluid")]
        public async Task TemplateIsRendered(string filename, string templatename)
        {
            var content = File.ReadAllText(filename);

            var report = JsonSerializer.Deserialize<Report>(content);

            var template = File.ReadAllText(templatename);

            var parseIsSuccessful = new FluidParser().TryParse(template, out var fluidTemplate, out var errors);

            Assert.True(parseIsSuccessful, String.Join("\n", errors));

            var context = new TemplateContext(report);

            var body = await fluidTemplate.RenderAsync(context);

            _output.WriteLine(body);

            Assert.NotEmpty(body);
        }
    }
}
