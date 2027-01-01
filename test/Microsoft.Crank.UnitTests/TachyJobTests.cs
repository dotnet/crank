// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;
using ControllerProgram = Microsoft.Crank.Controller.Program;
using TachyProgram = Microsoft.Crank.Jobs.Tachy.Program;

namespace Microsoft.Crank.UnitTests
{
    public class TachyJobTests
    {
        [Theory]
        [InlineData("http1", "--http1")]
        [InlineData("fasthttp", "--http1")]
        [InlineData("http", "--http1")]
        [InlineData("https", "--http1")]
        [InlineData("1.1", "--http1")]
        [InlineData("http2", "--http2")]
        [InlineData("h2", "--http2")]
        [InlineData("2.0", "--http2")]
        [InlineData("h2c", "--h2c")]
        [InlineData("http3", "--http3")]
        [InlineData("h3", "--http3")]
        [InlineData("3.0", "--http3")]
        public void ProtocolAliasesMapToTachyFlags(string inputProtocol, string expectedFlag)
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-c", "64", "-d", "10", "--protocol", inputProtocol, "https://localhost:5001/"
            });

            Assert.Null(parsed.ErrorMessage);
            Assert.Equal(expectedFlag, parsed.ProtocolFlag);
            Assert.Contains(expectedFlag, parsed.TachyArguments);
        }

        [Fact]
        public void GrpcWebSocketAndSseProtocolsSetFlags()
        {
            var grpc = TachyProgram.ParseAndNormalizeArguments(new[] { "-d", "5", "--protocol", "grpc", "http://localhost:5000/pkg.Svc/Call" });
            Assert.Null(grpc.ErrorMessage);
            Assert.True(grpc.IsGrpc);
            Assert.Contains("--grpc", grpc.TachyArguments);

            var ws = TachyProgram.ParseAndNormalizeArguments(new[] { "-d", "5", "--protocol", "ws", "ws://localhost:5000/ws" });
            Assert.Null(ws.ErrorMessage);
            Assert.True(ws.IsWebSocket);
            Assert.Contains("--ws", ws.TachyArguments);

            var sse = TachyProgram.ParseAndNormalizeArguments(new[] { "-d", "5", "--protocol", "sse", "http://localhost:5000/events" });
            Assert.Null(sse.ErrorMessage);
            Assert.True(sse.IsSse);
            Assert.Contains("--sse", sse.TachyArguments);
        }

        [Fact]
        public void UnknownProtocolProducesError()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[] { "-d", "5", "--protocol", "ftp", "http://localhost:5000/" });

            Assert.NotNull(parsed.ErrorMessage);
            Assert.Contains("Unknown protocol", parsed.ErrorMessage);
        }

        [Fact]
        public void RequestsTakesPrecedenceOverDefaultDuration()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-c", "32", "-W", "2", "-d", "15", "-n", "1000", "http://localhost:5000/"
            });

            Assert.Null(parsed.ErrorMessage);
            var runArgs = TachyProgram.BuildRunArguments(parsed, parsed.TachyArguments);

            Assert.Contains("-W", runArgs);
            Assert.Contains("2s", runArgs);
            Assert.Contains("-n", runArgs);
            Assert.Contains("1000", runArgs);
            Assert.DoesNotContain("-d", runArgs);
            Assert.Contains("--format", runArgs);
            Assert.Contains("json", runArgs);
        }

        [Fact]
        public void StagesTakesPrecedenceOverDefaultDuration()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-c", "32", "-d", "15", "--stage", "5s:100", "--stage", "5s:500", "http://localhost:5000/"
            });

            Assert.Null(parsed.ErrorMessage);
            Assert.True(parsed.HasStages);
            var runArgs = TachyProgram.BuildRunArguments(parsed, parsed.TachyArguments);

            Assert.Contains("--stage", runArgs);
            Assert.DoesNotContain("-d", runArgs);
        }

        [Fact]
        public void WarmupOnlyWhenDurationAndRequestsAreZero()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-c", "32", "-W", "5", "-d", "0", "-n", "0", "http://localhost:5000/"
            });

            Assert.Null(parsed.ErrorMessage);
            Assert.True(parsed.WarmupOnly);
        }

        [Fact]
        public void TargetUrlSkipsFlagValuesThatLookLikeUrls()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-d", "5",
                "-s", "https://example.com/scripts/bench.lua",
                "-f", "https://example.com/body.json",
                "http://127.0.0.1:5000/api"
            });

            Assert.Null(parsed.ErrorMessage);
            Assert.Equal("http://127.0.0.1:5000/api", parsed.TargetUrl);
        }

        [Fact]
        public void ZeroThreadsRateStreamsAndUnitPipelineAreOmitted()
        {
            var parsed = TachyProgram.ParseAndNormalizeArguments(new[]
            {
                "-c", "32", "-t", "0", "-R", "0", "-P", "1", "--max-concurrent-streams", "0", "-d", "5", "http://localhost:5000/"
            });

            Assert.Null(parsed.ErrorMessage);
            Assert.DoesNotContain("-t", parsed.TachyArguments);
            Assert.DoesNotContain("-R", parsed.TachyArguments);
            Assert.DoesNotContain("-P", parsed.TachyArguments);
            Assert.DoesNotContain("--max-concurrent-streams", parsed.TachyArguments);
        }

        [Fact]
        public void GetDownloadInfoResolvesAllSupportedPlatforms()
        {
            var linuxX64 = TachyProgram.GetDownloadInfo("0.1.0", OSPlatform.Linux, Architecture.X64);
            Assert.NotNull(linuxX64);
            Assert.EndsWith("/v0.1.0/tachy-v0.1.0-linux-x64.tar.gz", linuxX64.Value.ArchiveUrl);
            Assert.Equal("tachy", linuxX64.Value.BinaryName);
            Assert.False(linuxX64.Value.IsZip);

            var linuxArm64 = TachyProgram.GetDownloadInfo("v0.1.0", OSPlatform.Linux, Architecture.Arm64);
            Assert.NotNull(linuxArm64);
            Assert.EndsWith("/v0.1.0/tachy-v0.1.0-linux-arm64.tar.gz", linuxArm64.Value.ArchiveUrl);

            var macArm64 = TachyProgram.GetDownloadInfo("v0.1.0", OSPlatform.OSX, Architecture.Arm64);
            Assert.NotNull(macArm64);
            Assert.EndsWith("/v0.1.0/tachy-v0.1.0-macos-arm64.tar.gz", macArm64.Value.ArchiveUrl);

            var macX64 = TachyProgram.GetDownloadInfo("v0.1.0", OSPlatform.OSX, Architecture.X64);
            Assert.NotNull(macX64);
            Assert.EndsWith("/v0.1.0/tachy-v0.1.0-macos-x64.tar.gz", macX64.Value.ArchiveUrl);

            var winX64 = TachyProgram.GetDownloadInfo("v0.1.0", OSPlatform.Windows, Architecture.X64);
            Assert.NotNull(winX64);
            Assert.EndsWith("/v0.1.0/tachy-v0.1.0-windows-x64.zip", winX64.Value.ArchiveUrl);
            Assert.Equal("tachy.exe", winX64.Value.BinaryName);
            Assert.True(winX64.Value.IsZip);
            Assert.Equal("v0.1.0", TachyProgram.ParseTagFromReleaseUri(new Uri("https://github.com/sebastienros/tachy/releases/tag/v0.1.0")));
            Assert.Null(TachyProgram.ParseTagFromReleaseUri(new Uri("https://github.com/sebastienros/tachy/releases/latest")));
        }

        [Fact]
        public void ParseExpectedSha256MatchesFileName()
        {
            const string sums =
                "29b650cfe7bad842e9b34eb5ea43c92496076d884d4d56903aaa4adaf4075f45  tachy-v0.1.0-linux-arm64.tar.gz\n" +
                "01727b04d1b15616cd5dea3578e26b594db7e6767042258889866d91a5125b6d  tachy-v0.1.0-macos-arm64.tar.gz\n";

            Assert.Equal(
                "01727b04d1b15616cd5dea3578e26b594db7e6767042258889866d91a5125b6d",
                TachyProgram.ParseExpectedSha256(sums, "tachy-v0.1.0-macos-arm64.tar.gz"));
            Assert.Null(TachyProgram.ParseExpectedSha256(sums, "missing.tar.gz"));
        }

        [Fact]
        public void ExtractBinaryFromArchiveExtractsZipAndTarGz()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"tachy-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var expectedBytes = Encoding.UTF8.GetBytes("fake-tachy-binary-payload");

                // Test zip extraction
                var zipPath = Path.Combine(tempDir, "tachy.zip");
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry("tachy.exe");
                    using var stream = entry.Open();
                    stream.Write(expectedBytes, 0, expectedBytes.Length);
                }

                var zipOut = Path.Combine(tempDir, "extracted.exe");
                TachyProgram.ExtractBinaryFromArchive(zipPath, zipOut, "tachy.exe", isZip: true);
                Assert.Equal(expectedBytes, File.ReadAllBytes(zipOut));

                // Test tar.gz extraction
                var tarGzPath = Path.Combine(tempDir, "tachy.tar.gz");
                using (var fs = File.Create(tarGzPath))
                using (var gzip = new GZipStream(fs, CompressionMode.Compress))
                using (var tarWriter = new TarWriter(gzip))
                {
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, "tachy")
                    {
                        DataStream = new MemoryStream(expectedBytes)
                    };
                    tarWriter.WriteEntry(entry);
                }

                var tarOut = Path.Combine(tempDir, "extracted-tachy");
                TachyProgram.ExtractBinaryFromArchive(tarGzPath, tarOut, "tachy", isZip: false);
                Assert.Equal(expectedBytes, File.ReadAllBytes(tarOut));
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ParseMetricsExtractsStandardAndProtocolSpecificValues()
        {
            const string sampleJson = """
            {
              "spec": { "protocol": "h2c", "url": "http://127.0.0.1:5000/" },
              "result": {
                "bytesRead": 10485760,
                "bytesWritten": 2097152,
                "timeTakenSeconds": 2.0,
                "requestsTotal": 1005,
                "req1xx": 0,
                "req2xx": 1000,
                "req3xx": 2,
                "req4xx": 1,
                "req5xx": 2,
                "others": 3,
                "validationErrors": 1,
                "hashMismatches": 0,
                "wsMessages": 500,
                "sseEvents": 250,
                "grpcCodes": { "OK": 990, "UNAVAILABLE": 10 },
                "errors": [
                  { "description": "connection reset", "count": 2 },
                  { "description": "timeout", "count": 1 }
                ],
                "latency": {
                  "count": 1005,
                  "mean": 152.679,
                  "max": 487,
                  "meanNs": 152679.0,
                  "maxNs": 487875,
                  "percentiles": { "50": 148, "75": 162, "90": 186, "95": 204, "99": 247, "99.9": 301, "99.99": 392, "99.999": 487 },
                  "percentilesNs": { "50": 148223, "75": 162815, "90": 186111, "95": 204415, "99": 247551, "99.9": 301567, "99.99": 392191, "99.999": 487875 }
                },
                "rps": { "mean": 502.5, "max": 600.0 },
                "throughputBytesPerSec": 5242880.0
              }
            }
            """;

            var doc = JsonNode.Parse(sampleJson);
            var metrics = TachyProgram.ParseMetrics(doc["result"]);

            Assert.Equal(1008, metrics.TotalRequests);
            Assert.Equal(3, metrics.BadResponses); // 1 (4xx) + 2 (5xx) + 0 non-socket others
            Assert.Equal(3, metrics.SocketErrors); // 2 + 1
            Assert.Equal(1, metrics.ValidationErrors);
            Assert.Equal(0.148223, metrics.LatencyP50Ms, precision: 6);
            Assert.Equal(0.162815, metrics.LatencyP75Ms, precision: 6);
            Assert.Equal(0.186111, metrics.LatencyP90Ms, precision: 6);
            Assert.Equal(0.204415, metrics.LatencyP95Ms, precision: 6);
            Assert.Equal(0.247551, metrics.LatencyP99Ms, precision: 6);
            Assert.Equal(0.301567, metrics.LatencyP999Ms, precision: 6);
            Assert.Equal(0.392191, metrics.LatencyP9999Ms, precision: 6);
            Assert.Equal(0.487875, metrics.LatencyP99999Ms, precision: 6);
            Assert.Equal(0.152679, metrics.LatencyMeanMs, precision: 6);
            Assert.Equal(0.487875, metrics.LatencyMaxMs, precision: 6);
            Assert.Equal(502.5, metrics.RpsMean, precision: 3);
            Assert.Equal(600.0, metrics.RpsMax, precision: 3);
            Assert.Equal(5.0, metrics.ThroughputMBps, precision: 3);
            Assert.Equal(500, metrics.WsMessages);
            Assert.Equal(250, metrics.SseEvents);
            Assert.True(metrics.HasGrpcCodes);
            Assert.Equal(990, metrics.GrpcOk);
            Assert.Equal(10, metrics.GrpcErrors);
        }

        [Fact]
        public async Task TachyYamlBuildsValidControllerConfigurationAndEscapesQuotes()
        {
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
            var tachyYmlPath = Path.Combine(repoRoot, "src", "Microsoft.Crank.Jobs.Tachy", "tachy.yml");
            Assert.True(File.Exists(tachyYmlPath), $"Expected tachy.yml at {tachyYmlPath}");

            var tempScenario = Path.Combine(Path.GetTempPath(), $"tachy-yml-test-{Guid.NewGuid():N}.yml");
            try
            {
                await File.WriteAllTextAsync(tempScenario, """
                scenarios:
                  test:
                    load:
                      job: tachy
                      variables:
                        serverScheme: http
                        serverAddress: 127.0.0.1
                        serverPort: 5100
                        path: /echo
                        connections: 16
                        warmup: 1
                        duration: 2
                        transport: fasthttp
                        verb: POST
                        body: '{"hello": "crank"}'
                        expectBody: 'echo:{"hello": "crank"}'
                        customHeaders:
                          - 'content-type: application/json'
                          - 'x-url: https://example.com:8443/v1'
                profiles:
                  local:
                    jobs:
                      load:
                        endpoints:
                          - http://localhost:5010
                """);

                var config = await ControllerProgram.BuildConfigurationAsync(
                    new[] { tachyYmlPath, tempScenario },
                    scenarioName: "test",
                    customJobs: Array.Empty<string>(),
                    arguments: Array.Empty<KeyValuePair<string, string>>(),
                    commandLineVariables: new JsonObject(),
                    profileNames: new[] { "local" },
                    scripts: Array.Empty<string>(),
                    interval: 1);

                Assert.True(config.Jobs.TryGetValue("load", out var loadJob));
                Assert.Contains("--protocol fasthttp", loadJob.Arguments);
                Assert.Contains("-m POST", loadJob.Arguments);
                Assert.Contains("-b \"{\\\"hello\\\": \\\"crank\\\"}\"", loadJob.Arguments);
                Assert.Contains("--expect-body \"echo:{\\\"hello\\\": \\\"crank\\\"}\"", loadJob.Arguments);
                Assert.Contains("--header \"content-type: application/json\"", loadJob.Arguments);
                Assert.Contains("--header \"x-url: https://example.com:8443/v1\"", loadJob.Arguments);
                Assert.Contains("http://127.0.0.1:5100/echo", loadJob.Arguments);
            }
            finally
            {
                if (File.Exists(tempScenario))
                {
                    File.Delete(tempScenario);
                }
            }
        }
    }
}
