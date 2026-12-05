using System;
using Microsoft.Crank.Models;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class JobMixedVersionCompatTests
    {
        // PR A adds DotNetTraceBufferSizeMB and DotNetTraceRequestRundown to
        // Job. PR B adds DotNetTraceCollectMode and DotNetTraceStopTimeoutSec.
        // To preserve back-compat in mixed-version deployments (new agent + old
        // controller, or vice versa), the defaults must reproduce today's exact
        // behavior so a JSON payload from a controller release that predates
        // these fields deserializes into a Job whose runtime values match what
        // the legacy code path used.
        //
        // Today's behavior:
        //   * Hardcoded circular buffer = 256 MB
        //     (Startup.cs StartDotNetTrace literal pre-PR-A)
        //   * Implicit requestRundown = true
        //     (default of the 2-arg StartEventPipeSession overload)
        //   * In-process EventPipe via DiagnosticsClient (the only path)
        //     -- represented post-PR-B as DotNetTraceCollectMode = "default"
        //   * Per-mode stop timeout default applies only in CLI modes;
        //     DotNetTraceStopTimeoutSec = 0 sentinel means "use the
        //     mode-specific default".

        [Fact]
        public void NewJobInstance_DotNetTraceDefaults_MatchLegacyBehavior()
        {
            var job = new Job();

            Assert.Equal(256, job.DotNetTraceBufferSizeMB);
            Assert.True(job.DotNetTraceRequestRundown);
            Assert.Equal("default", job.DotNetTraceCollectMode);
            Assert.Equal(0, job.DotNetTraceStopTimeoutSec);
        }

        [Fact]
        public void Deserialize_PrePrAControllerPayload_FillsLegacyDefaults()
        {
            // Hand-crafted payload representative of what a pre-PR-A
            // controller would send: the new fields are absent.
            const string legacyPayload = @"{
                ""DotNetTrace"": true,
                ""DotNetTraceProviders"": ""cpu-sampling""
            }";

            var job = JsonSerializer.Deserialize<Job>(legacyPayload);

            Assert.NotNull(job);
            Assert.True(job.DotNetTrace);
            Assert.Equal("cpu-sampling", job.DotNetTraceProviders);
            // Defaults filled in by the new agent must match today's behavior.
            Assert.Equal(256, job.DotNetTraceBufferSizeMB);
            Assert.True(job.DotNetTraceRequestRundown);
            Assert.Equal("default", job.DotNetTraceCollectMode);
            Assert.Equal(0, job.DotNetTraceStopTimeoutSec);
        }

        [Fact]
        public void Deserialize_PrePrBControllerPayload_FillsPrBDefaults()
        {
            // Hand-crafted payload representative of what a PR-A-era controller
            // (which knows the buffer / rundown knobs but not the CLI-mode
            // knobs) would send to a PR-B-era agent.
            const string prAPayload = @"{
                ""DotNetTrace"": true,
                ""DotNetTraceProviders"": ""gc-collect"",
                ""DotNetTraceBufferSizeMB"": 512,
                ""DotNetTraceRequestRundown"": false
            }";

            var job = JsonSerializer.Deserialize<Job>(prAPayload);

            Assert.NotNull(job);
            Assert.Equal(512, job.DotNetTraceBufferSizeMB);
            Assert.False(job.DotNetTraceRequestRundown);
            // PR B knobs default to today's behavior: in-process mode, per-mode timeout.
            Assert.Equal("default", job.DotNetTraceCollectMode);
            Assert.Equal(0, job.DotNetTraceStopTimeoutSec);
        }

        [Fact]
        public void Deserialize_PopulatesExistingCollectionsAndLegacyArgumentProperties()
        {
            const string payload = """
                {
                    "dotnetTrace": true,
                    "endpoints": ["/health"],
                    "options": {
                        "downloadFiles": ["result.json"]
                    },
                    "OutputFiles": ["output.txt"]
                }
                """;

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate
            };
            var job = JsonSerializer.Deserialize<Job>(payload, options);

            Assert.True(job.DotNetTrace);
            Assert.Equal(["/health"], job.Endpoints);
            Assert.Equal(["result.json"], job.Options.DownloadFiles);
            Assert.Equal(["output.txt"], job.OutputFilesArgument);
            Assert.Equal(1, JsonSerializer.Serialize(job).Split("\"OutputFiles\"", StringSplitOptions.None).Length - 1);
        }

        [Fact]
        public void Deserialize_PopulatesJobStatisticsFields()
        {
            const string payload = """
                {
                    "Metadata": [{ "Name": "rps", "Aggregate": "Avg" }],
                    "Measurements": [{ "Name": "rps", "Value": 42.5 }]
                }
                """;
            var statistics = JsonSerializer.Deserialize<JobStatistics>(payload, new JsonSerializerOptions
            {
                Converters = { new ObjectJsonConverter() }
            });

            Assert.Equal("rps", Assert.Single(statistics.Metadata).Name);
            Assert.Equal(42.5, Assert.IsType<double>(Assert.Single(statistics.Measurements).Value));
        }

        [Fact]
        public void Deserialize_ConvertsObjectValuesToNativeScalars()
        {
            const string payload = """
                {
                    "jobs": {
                        "load": {
                            "results": {
                                "requestsPerSecond": 42.5,
                                "isWarm": true
                            }
                        }
                    }
                }
                """;
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                Converters = { new ObjectJsonConverter() }
            };

            var results = JsonSerializer.Deserialize<JobResults>(payload, options);

            Assert.Equal(42.5, Assert.IsType<double>(results.Jobs["load"].Results["requestsPerSecond"]));
            Assert.True(Assert.IsType<bool>(results.Jobs["load"].Results["isWarm"]));
        }

        [Fact]
        public void Serialize_NewJob_RoundTripsNewKnobs()
        {
            // New controller + new agent: explicit values round-trip cleanly.
            var original = new Job
            {
                DotNetTrace = true,
                DotNetTraceProviders = "gc-collect",
                DotNetTraceBufferSizeMB = 512,
                DotNetTraceRequestRundown = false,
                DotNetTraceCollectMode = "collect-linux",
                DotNetTraceStopTimeoutSec = 240,
            };

            var json = JsonSerializer.Serialize(original);
            var roundTripped = JsonSerializer.Deserialize<Job>(json);

            Assert.Equal(512, roundTripped.DotNetTraceBufferSizeMB);
            Assert.False(roundTripped.DotNetTraceRequestRundown);
            Assert.Equal("collect-linux", roundTripped.DotNetTraceCollectMode);
            Assert.Equal(240, roundTripped.DotNetTraceStopTimeoutSec);
        }
    }
}
