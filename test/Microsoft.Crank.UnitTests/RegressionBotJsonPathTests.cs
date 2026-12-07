// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Text.Json.Nodes;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class RegressionBotJsonPathTests
    {
        private const string Document = """
            {
                "jobs": {
                    "load": {
                        "results": { "wrk/rps/mean": 42 },
                        "measurements": [
                            { "name": "other", "value": 7 },
                            { "name": "rps", "value": 42 }
                        ]
                    },
                    "second": {
                        "results": { "wrk/rps/mean": 100 }
                    }
                }
            }
            """;

        [Theory]
        [InlineData("jobs.load.results['wrk/rps/mean']")]
        [InlineData("$.jobs.load.results['wrk/rps/mean']")]
        [InlineData("['jobs']['load']['results']['wrk/rps/mean']")]
        [InlineData("$.jobs.*.results['wrk/rps/mean']")]
        [InlineData("$..['wrk/rps/mean']")]
        [InlineData("jobs.load.measurements[?(@.name == 'rps')].value")]
        [InlineData("jobs.load.measurements[1].value")]
        [InlineData("jobs.load.measurements[-1].value")]
        public void SelectsFirstMatchingMetric(string path)
        {
            var value = RegressionBot.Program.GetJsonPath(JsonNode.Parse(Document), path);

            Assert.Equal(42, value.GetValue<int>());
        }

        [Fact]
        public void MissingMetricReturnsNull()
        {
            Assert.Null(RegressionBot.Program.GetJsonPath(JsonNode.Parse(Document), "jobs.missing.results.rps"));
        }

        [Fact]
        public void InvalidExpressionIsReported()
        {
            Assert.Throws<FormatException>(() =>
                RegressionBot.Program.GetJsonPath(JsonNode.Parse(Document), "jobs.load.measurements[?"));
        }
    }
}
