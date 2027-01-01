// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Crank.EventSources;

namespace Microsoft.Crank.Jobs.Tachy
{
    public static class Program
    {
        public const string DefaultTachyVersion = "v0.1.0";

        private static readonly HttpClient _httpClient;
        private static readonly HttpClientHandler _httpClientHandler;
        private static readonly HttpClient _benchmarkHttpClient;

        private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
        {
            "-c", "--connections",
            "-t", "--threads",
            "-d", "--duration",
            "-n", "--requests",
            "-w", "-W", "--warmup",
            "-r", "-R", "--rate",
            "--stage",
            "--pacing",
            "--burst",
            "-P", "--pipeline",
            "-T", "--timeout",
            "-s", "--script",
            "--script-arg",
            "--threshold",
            "--protocol",
            "--grpc-payload-hex",
            "--ws-message",
            "--max-concurrent-streams", "--h2-streams",
            "--max-requests-per-conn",
            "--resolve",
            "--connect-to",
            "--local-addr",
            "--unix-socket",
            "--proxy",
            "--socks5",
            "--cert",
            "--key",
            "--cacert",
            "--tls-min",
            "--sni",
            "-m", "--method",
            "-H", "--header",
            "-b", "--body",
            "--body-base64",
            "-f", "--body-file",
            "--upload-file",
            "--urls-file",
            "--bodies-file",
            "--data-file",
            "--max-redirects",
            "-u", "--basic-auth",
            "--bearer",
            "--aws-sigv4",
            "--accept-encoding",
            "--compress-body",
            "--expect-status",
            "--expect-body",
            "--save-response",
            "-p", "--print",
            "-o", "--format",
            "--json-out",
            "--csv-out",
            "--html-out",
            "--prom-out",
            "--prom-push",
            "--hdr-out",
            "--tachy-version",
            "--tachy-path",
        };

        private static readonly HashSet<string> DownloadableFileFlags = new(StringComparer.Ordinal)
        {
            "-f", "--body-file",
            "-s", "--script",
            "--cert",
            "--key",
            "--cacert",
            "--data-file",
            "--urls-file",
            "--bodies-file",
        };

        static Program()
        {
            _httpClientHandler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            _httpClient = new HttpClient(_httpClientHandler);

            // Only benchmark targets may use self-signed certificates, not artifact downloads.
            _benchmarkHttpClient = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
        }

        static async Task<int> Main(string[] args)
        {
            Console.WriteLine("Tachy Client");
            Console.WriteLine("args: " + string.Join(' ', args));

            var tempFiles = new List<string>();

            try
            {
                var parsed = ParseAndNormalizeArguments(args);
                if (parsed.ErrorMessage != null)
                {
                    Console.WriteLine(parsed.ErrorMessage);
                    return -1;
                }

                Console.Write("Measuring first request ... ");
                await MeasureFirstRequest(parsed);

                var tachyFileName = await ResolveTachyBinaryAsync(parsed.TachyPath, parsed.TachyVersion);
                if (string.IsNullOrEmpty(tachyFileName))
                {
                    return -1;
                }

                var finalArgs = await MaterializeFilesAsync(parsed, tempFiles);

                if (parsed.WarmupOnly)
                {
                    var warmupArgs = new List<string>(finalArgs)
                    {
                        "-d", FormatDuration(parsed.Warmup),
                        "--no-tui"
                    };

                    if (!parsed.HasPrintSpec)
                    {
                        warmupArgs.Add("-p");
                        warmupArgs.Add("r");
                    }

                    warmupArgs.Add("--format");
                    warmupArgs.Add(parsed.OutputFormat);

                    var (warmupExitCode, _) = await RunTachyProcessAsync(tachyFileName, warmupArgs, trackChildProcess: false);
                    if (warmupExitCode != 0)
                    {
                        Console.WriteLine("Failed to run tachy warmup.");
                        return warmupExitCode;
                    }

                    Console.WriteLine("Benchmark skipped");
                    return 0;
                }

                var runArgs = BuildRunArguments(parsed, finalArgs);
                var (exitCode, output) = await RunTachyProcessAsync(tachyFileName, runArgs, trackChildProcess: true);

                // Exit code 3 means the benchmark ran to completion but one or more --threshold SLA gates failed.
                // Still emit metrics when valid JSON was produced, then propagate exit code 3.
                if (exitCode != 0 && exitCode != 3)
                {
                    return exitCode;
                }

                if (parsed.OutputFormat == "json" && !string.IsNullOrWhiteSpace(output))
                {
                    var jsonPayload = ExtractJsonPayload(output);
                    if (!string.IsNullOrWhiteSpace(jsonPayload))
                    {
                        var document = JsonNode.Parse(jsonPayload);
                        if (document != null)
                        {
                            EmitMeasurements(document, jsonPayload, parsed.IncludeUncorrectedLatency);
                        }
                    }
                }

                return exitCode;
            }
            finally
            {
                foreach (var tempFile in tempFiles)
                {
                    CleanTempFile(tempFile);
                }
            }
        }

        public sealed class ParsedArguments
        {
            public List<string> TachyArguments { get; } = new();
            public string Warmup { get; set; }
            public string Duration { get; set; }
            public long Requests { get; set; }
            public bool HasStages { get; set; }
            public bool HasScript { get; set; }
            public bool HasPrintSpec { get; set; }
            public bool IncludeUncorrectedLatency { get; set; }
            public string OutputFormat { get; set; } = "json";
            public string BodyBase64 { get; set; }
            public string TachyVersion { get; set; } = DefaultTachyVersion;
            public string TachyPath { get; set; }
            public string TargetUrl { get; set; }
            public string ProtocolFlag { get; set; }
            public bool IsGrpc { get; set; }
            public bool IsWebSocket { get; set; }
            public bool IsSse { get; set; }
            public bool UsesUnixSocket { get; set; }
            public bool WarmupOnly { get; set; }
            public string ErrorMessage { get; set; }
        }

        public static ParsedArguments ParseAndNormalizeArguments(string[] args)
        {
            var parsed = new ParsedArguments();
            var i = 0;

            while (i < args.Length)
            {
                var raw = args[i];
                var flag = raw;
                string inlineValue = null;

                if (raw.StartsWith("--", StringComparison.Ordinal))
                {
                    var eqIndex = raw.IndexOf('=');
                    if (eqIndex > 0)
                    {
                        flag = raw.Substring(0, eqIndex);
                        inlineValue = raw.Substring(eqIndex + 1);
                    }
                }

                string ConsumeValue()
                {
                    if (inlineValue != null)
                    {
                        return inlineValue;
                    }

                    if (i + 1 >= args.Length)
                    {
                        parsed.ErrorMessage = $"Missing value for argument '{flag}'";
                        return null;
                    }

                    return args[++i];
                }

                switch (flag)
                {
                    case "-w":
                    case "-W":
                    case "--warmup":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.Warmup = val;
                        break;
                    }
                    case "-d":
                    case "--duration":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.Duration = val;
                        break;
                    }
                    case "-n":
                    case "--requests":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (!long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var reqs) || reqs < 0)
                        {
                            parsed.ErrorMessage = $"Invalid value for {flag}: '{val}'";
                            return parsed;
                        }
                        parsed.Requests = reqs;
                        break;
                    }
                    case "-o":
                    case "--format":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        var normalizedFormat = val.ToLowerInvariant() switch
                        {
                            "json" or "j" => "json",
                            "plain-text" or "pt" or "text" => "plain-text",
                            _ => null
                        };
                        if (normalizedFormat == null)
                        {
                            parsed.ErrorMessage = $"Valid values for {flag} are json or plain-text (got '{val}')";
                            return parsed;
                        }
                        parsed.OutputFormat = normalizedFormat;
                        break;
                    }
                    case "-p":
                    case "--print":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.HasPrintSpec = true;
                        parsed.TachyArguments.Add("-p");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    case "--protocol":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (!TryApplyProtocol(val, parsed, out var protoError))
                        {
                            parsed.ErrorMessage = protoError;
                            return parsed;
                        }
                        break;
                    }
                    case "--body-base64":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.BodyBase64 = val;
                        break;
                    }
                    case "--tachy-version":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.TachyVersion = NormalizeVersion(val);
                        break;
                    }
                    case "--tachy-path":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.TachyPath = val;
                        break;
                    }
                    case "-t":
                    case "--threads":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) && t > 0)
                        {
                            parsed.TachyArguments.Add("-t");
                            parsed.TachyArguments.Add(val);
                        }
                        break;
                    }
                    case "-r":
                    case "-R":
                    case "--rate":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) && r > 0)
                        {
                            parsed.TachyArguments.Add("-R");
                            parsed.TachyArguments.Add(val);
                        }
                        break;
                    }
                    case "-P":
                    case "--pipeline":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p > 1)
                        {
                            parsed.TachyArguments.Add("-P");
                            parsed.TachyArguments.Add(val);
                        }
                        break;
                    }
                    case "--max-concurrent-streams":
                    case "--h2-streams":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s > 0)
                        {
                            parsed.TachyArguments.Add("--max-concurrent-streams");
                            parsed.TachyArguments.Add(val);
                        }
                        break;
                    }
                    case "-T":
                    case "--timeout":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        if (!IsZeroDuration(val))
                        {
                            parsed.TachyArguments.Add("-T");
                            parsed.TachyArguments.Add(FormatDuration(val));
                        }
                        break;
                    }
                    case "--stage":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.HasStages = true;
                        parsed.TachyArguments.Add("--stage");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    case "-s":
                    case "--script":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.HasScript = true;
                        parsed.TachyArguments.Add("-s");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    case "--u-latency":
                    case "--u_latency":
                    {
                        parsed.IncludeUncorrectedLatency = true;
                        parsed.TachyArguments.Add("--u-latency");
                        break;
                    }
                    case "--http1":
                    case "--fasthttp":
                    {
                        parsed.ProtocolFlag = "--http1";
                        parsed.TachyArguments.Add("--http1");
                        break;
                    }
                    case "--http2":
                    {
                        parsed.ProtocolFlag = "--http2";
                        parsed.TachyArguments.Add("--http2");
                        break;
                    }
                    case "--h2c":
                    {
                        parsed.ProtocolFlag = "--h2c";
                        parsed.TachyArguments.Add("--h2c");
                        break;
                    }
                    case "--http3":
                    {
                        parsed.ProtocolFlag = "--http3";
                        parsed.TachyArguments.Add("--http3");
                        break;
                    }
                    case "--grpc":
                    {
                        parsed.IsGrpc = true;
                        parsed.TachyArguments.Add("--grpc");
                        break;
                    }
                    case "--grpc-payload-hex":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.IsGrpc = true;
                        parsed.TachyArguments.Add("--grpc-payload-hex");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    case "--ws":
                    {
                        parsed.IsWebSocket = true;
                        parsed.TachyArguments.Add("--ws");
                        break;
                    }
                    case "--ws-message":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.IsWebSocket = true;
                        parsed.TachyArguments.Add("--ws-message");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    case "--sse":
                    {
                        parsed.IsSse = true;
                        parsed.TachyArguments.Add("--sse");
                        break;
                    }
                    case "--unix-socket":
                    {
                        var val = ConsumeValue();
                        if (parsed.ErrorMessage != null) return parsed;
                        parsed.UsesUnixSocket = true;
                        parsed.TachyArguments.Add("--unix-socket");
                        parsed.TachyArguments.Add(val);
                        break;
                    }
                    default:
                    {
                        if (ValueFlags.Contains(flag))
                        {
                            var val = ConsumeValue();
                            if (parsed.ErrorMessage != null) return parsed;
                            parsed.TachyArguments.Add(flag);
                            parsed.TachyArguments.Add(val);
                        }
                        else
                        {
                            if (!raw.StartsWith("-", StringComparison.Ordinal) && parsed.TargetUrl == null)
                            {
                                parsed.TargetUrl = raw;
                                if (raw.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                                    raw.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
                                {
                                    parsed.IsWebSocket = true;
                                }
                            }

                            parsed.TachyArguments.Add(raw);
                        }
                        break;
                    }
                }

                i++;
            }

            var hasDuration = !IsZeroDuration(parsed.Duration);
            var hasWarmup = !IsZeroDuration(parsed.Warmup);
            var hasRequests = parsed.Requests > 0;

            if (!hasDuration && !hasRequests && !parsed.HasStages)
            {
                if (hasWarmup)
                {
                    parsed.WarmupOnly = true;
                }
                else if (!parsed.HasScript)
                {
                    parsed.ErrorMessage = "Couldn't find valid -d, -n, or --stage arguments";
                }
            }

            return parsed;
        }

        public static List<string> BuildRunArguments(ParsedArguments parsed, List<string> materializedArgs)
        {
            var runArgs = new List<string>(materializedArgs);

            if (!IsZeroDuration(parsed.Warmup))
            {
                runArgs.Add("-W");
                runArgs.Add(FormatDuration(parsed.Warmup));
            }

            if (parsed.Requests > 0)
            {
                runArgs.Add("-n");
                runArgs.Add(parsed.Requests.ToString(CultureInfo.InvariantCulture));
            }
            else if (!parsed.HasStages && !IsZeroDuration(parsed.Duration))
            {
                runArgs.Add("-d");
                runArgs.Add(FormatDuration(parsed.Duration));
            }

            runArgs.Add("--no-tui");

            if (!parsed.HasPrintSpec)
            {
                runArgs.Add("-p");
                runArgs.Add("r");
            }

            runArgs.Add("--format");
            runArgs.Add(parsed.OutputFormat);

            return runArgs;
        }

        private static bool TryApplyProtocol(string value, ParsedArguments parsed, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            switch (value.Trim().ToLowerInvariant())
            {
                case "http":
                case "https":
                case "http1":
                case "http/1.1":
                case "1.0":
                case "1.1":
                case "fasthttp":
                    parsed.ProtocolFlag = "--http1";
                    parsed.TachyArguments.Add("--http1");
                    return true;
                case "http2":
                case "h2":
                case "http/2":
                case "2":
                case "2.0":
                    parsed.ProtocolFlag = "--http2";
                    parsed.TachyArguments.Add("--http2");
                    return true;
                case "h2c":
                    parsed.ProtocolFlag = "--h2c";
                    parsed.TachyArguments.Add("--h2c");
                    return true;
                case "http3":
                case "h3":
                case "http/3":
                case "3":
                case "3.0":
                    parsed.ProtocolFlag = "--http3";
                    parsed.TachyArguments.Add("--http3");
                    return true;
                case "grpc":
                    parsed.IsGrpc = true;
                    parsed.TachyArguments.Add("--grpc");
                    return true;
                case "grpc-h2c":
                case "grpcc":
                    parsed.IsGrpc = true;
                    parsed.ProtocolFlag = "--h2c";
                    parsed.TachyArguments.Add("--grpc");
                    parsed.TachyArguments.Add("--h2c");
                    return true;
                case "ws":
                case "wss":
                case "websocket":
                case "websockets":
                    parsed.IsWebSocket = true;
                    parsed.TachyArguments.Add("--ws");
                    return true;
                case "sse":
                    parsed.IsSse = true;
                    parsed.TachyArguments.Add("--sse");
                    return true;
                default:
                    error = $"Unknown protocol '{value}'. Expected one of: http1, http2, h2, h2c, http3, h3, grpc, ws, sse (or fasthttp, http, https, 1.1, 2.0, 3.0).";
                    return false;
            }
        }

        private static async Task<List<string>> MaterializeFilesAsync(ParsedArguments parsed, List<string> tempFiles)
        {
            var result = new List<string>(parsed.TachyArguments.Count + 2);

            for (var i = 0; i < parsed.TachyArguments.Count; i++)
            {
                var arg = parsed.TachyArguments[i];
                result.Add(arg);

                if (DownloadableFileFlags.Contains(arg) && i + 1 < parsed.TachyArguments.Count)
                {
                    var val = parsed.TachyArguments[++i];
                    if (IsHttpUrl(val))
                    {
                        var tempFile = await DownloadToTempFileAsync(val);
                        tempFiles.Add(tempFile);
                        result.Add(tempFile);
                    }
                    else
                    {
                        result.Add(val);
                    }
                }
                else if (arg == "--upload-file" && i + 1 < parsed.TachyArguments.Count)
                {
                    var val = parsed.TachyArguments[++i];
                    var eqIndex = val.IndexOf('=');
                    if (eqIndex > 0)
                    {
                        var field = val.Substring(0, eqIndex);
                        var pathOrUrl = val.Substring(eqIndex + 1);
                        if (IsHttpUrl(pathOrUrl))
                        {
                            var tempFile = await DownloadToTempFileAsync(pathOrUrl);
                            tempFiles.Add(tempFile);
                            result.Add($"{field}={tempFile}");
                        }
                        else
                        {
                            result.Add(val);
                        }
                    }
                    else
                    {
                        result.Add(val);
                    }
                }
            }

            if (!string.IsNullOrEmpty(parsed.BodyBase64))
            {
                var bytes = Convert.FromBase64String(parsed.BodyBase64);
                var bodyFile = Path.Combine(Path.GetTempPath(), $"tachy-body-{Guid.NewGuid():N}.bin");
                await File.WriteAllBytesAsync(bodyFile, bytes);
                tempFiles.Add(bodyFile);
                result.Add("-f");
                result.Add(bodyFile);
            }

            return result;
        }

        public static (string ArchiveUrl, string ChecksumsUrl, string BinaryName, bool IsZip)? GetDownloadInfo(
            string version,
            OSPlatform platform,
            Architecture architecture)
        {
            version = NormalizeVersion(version);
            var baseUrl = $"https://github.com/sebastienros/tachy/releases/download/{version}";
            var checksumsUrl = $"{baseUrl}/SHA256SUMS";

            if (platform == OSPlatform.Windows)
            {
                if (architecture == Architecture.X64)
                {
                    return ($"{baseUrl}/tachy-{version}-windows-x64.zip", checksumsUrl, "tachy.exe", true);
                }

                return null;
            }

            if (platform == OSPlatform.Linux)
            {
                return architecture switch
                {
                    Architecture.Arm64 => ($"{baseUrl}/tachy-{version}-linux-arm64.tar.gz", checksumsUrl, "tachy", false),
                    Architecture.X64 => ($"{baseUrl}/tachy-{version}-linux-x64.tar.gz", checksumsUrl, "tachy", false),
                    _ => null
                };
            }

            if (platform == OSPlatform.OSX)
            {
                return architecture switch
                {
                    Architecture.Arm64 => ($"{baseUrl}/tachy-{version}-macos-arm64.tar.gz", checksumsUrl, "tachy", false),
                    Architecture.X64 => ($"{baseUrl}/tachy-{version}-macos-x64.tar.gz", checksumsUrl, "tachy", false),
                    _ => null
                };
            }

            return null;
        }

        private static async Task<string> ResolveTachyBinaryAsync(string explicitPath, string version)
        {
            if (!string.IsNullOrEmpty(explicitPath))
            {
                if (!File.Exists(explicitPath))
                {
                    Console.WriteLine($"Specified tachy binary not found: {explicitPath}");
                    return null;
                }

                return explicitPath;
            }

            OSPlatform platform;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                platform = OSPlatform.Windows;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                platform = OSPlatform.Linux;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                platform = OSPlatform.OSX;
            }
            else
            {
                Console.WriteLine("Unsupported platform");
                return null;
            }

            var normalizedVersion = await ResolveVersionAsync(version);
            if (string.IsNullOrEmpty(normalizedVersion))
            {
                return null;
            }

            var downloadInfo = GetDownloadInfo(normalizedVersion, platform, RuntimeInformation.ProcessArchitecture);
            if (downloadInfo == null)
            {
                Console.WriteLine($"Unsupported platform/architecture: {platform}/{RuntimeInformation.ProcessArchitecture}");
                return null;
            }

            var (archiveUrl, checksumsUrl, binaryName, isZip) = downloadInfo.Value;
            var cacheDir = Path.Combine(Path.GetTempPath(), ".crank", "tachy", normalizedVersion);
            var tachyFileName = Path.Combine(cacheDir, binaryName);

            if (!File.Exists(tachyFileName))
            {
                Directory.CreateDirectory(cacheDir);

                var archiveFileName = Path.GetFileName(new Uri(archiveUrl).AbsolutePath);
                var tempArchivePath = Path.Combine(cacheDir, $"{archiveFileName}.{Guid.NewGuid():N}.tmp");
                var tempBinaryPath = Path.Combine(cacheDir, $"{binaryName}.{Guid.NewGuid():N}.tmp");

                try
                {
                    Console.WriteLine($"Downloading tachy from {archiveUrl}");

                    using (var downloadStream = await _httpClient.GetStreamAsync(archiveUrl))
                    using (var fileStream = File.Create(tempArchivePath))
                    {
                        await downloadStream.CopyToAsync(fileStream);
                        await fileStream.FlushAsync();
                    }

                    await VerifyChecksumIfAvailableAsync(checksumsUrl, archiveFileName, tempArchivePath);

                    ExtractBinaryFromArchive(tempArchivePath, tempBinaryPath, binaryName, isZip);

                    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                    {
                        File.SetUnixFileMode(
                            tempBinaryPath,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }

                    try
                    {
                        File.Move(tempBinaryPath, tachyFileName, overwrite: false);
                    }
                    catch (IOException) when (File.Exists(tachyFileName))
                    {
                        // Another concurrent client job finished caching the binary first.
                    }
                }
                finally
                {
                    CleanTempFile(tempArchivePath);
                    CleanTempFile(tempBinaryPath);
                }
            }

            return tachyFileName;
        }

        private static async Task VerifyChecksumIfAvailableAsync(string checksumsUrl, string archiveFileName, string archivePath)
        {
            string checksumsText;
            try
            {
                checksumsText = await _httpClient.GetStringAsync(checksumsUrl);
            }
            catch (HttpRequestException)
            {
                return;
            }

            var expectedHash = ParseExpectedSha256(checksumsText, archiveFileName);
            if (expectedHash == null)
            {
                return;
            }

            await using var stream = File.OpenRead(archivePath);
            var hashBytes = await SHA256.HashDataAsync(stream);
            var actualHash = Convert.ToHexStringLower(hashBytes);

            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 checksum mismatch for {archiveFileName}. Expected {expectedHash}, got {actualHash}.");
            }
        }

        public static string ParseExpectedSha256(string checksumsContent, string fileName)
        {
            if (string.IsNullOrWhiteSpace(checksumsContent) || string.IsNullOrWhiteSpace(fileName))
            {
                return null;
            }

            using var reader = new StringReader(checksumsContent);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;

                var parts = trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var entryName = parts[1].TrimStart('*');
                    if (string.Equals(Path.GetFileName(entryName), fileName, StringComparison.Ordinal))
                    {
                        return parts[0];
                    }
                }
            }

            return null;
        }

        public static void ExtractBinaryFromArchive(string archivePath, string destinationPath, string binaryName, bool isZip)
        {
            if (isZip)
            {
                using var archive = ZipFile.OpenRead(archivePath);
                var entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), binaryName, StringComparison.OrdinalIgnoreCase));

                if (entry == null)
                {
                    throw new FileNotFoundException($"Could not find '{binaryName}' inside archive '{archivePath}'.");
                }

                using var entryStream = entry.Open();
                using var outStream = File.Create(destinationPath);
                entryStream.CopyTo(outStream);
                return;
            }

            using var fs = File.OpenRead(archivePath);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);
            using var tarReader = new TarReader(gzip);

            TarEntry tarEntry;
            while ((tarEntry = tarReader.GetNextEntry()) != null)
            {
                if (tarEntry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile &&
                    string.Equals(Path.GetFileName(tarEntry.Name), binaryName, StringComparison.Ordinal))
                {
                    if (tarEntry.DataStream == null)
                    {
                        throw new InvalidDataException($"Tar entry '{tarEntry.Name}' has no data stream.");
                    }

                    using var outStream = File.Create(destinationPath);
                    tarEntry.DataStream.CopyTo(outStream);
                    return;
                }
            }

            throw new FileNotFoundException($"Could not find '{binaryName}' inside archive '{archivePath}'.");
        }

        private static async Task<(int ExitCode, string StandardOutput)> RunTachyProcessAsync(
            string tachyFileName,
            List<string> arguments,
            bool trackChildProcess)
        {
            var process = new Process
            {
                StartInfo =
                {
                    FileName = tachyFileName,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
                EnableRaisingEvents = true
            };

            foreach (var arg in arguments)
            {
                process.StartInfo.ArgumentList.Add(arg);
            }

            var outputBuilder = new StringBuilder();

            process.OutputDataReceived += (_, e) =>
            {
                if (e?.Data != null)
                {
                    Console.WriteLine(e.Data);

                    lock (outputBuilder)
                    {
                        outputBuilder.AppendLine(e.Data);
                    }
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e?.Data != null)
                {
                    Console.Error.WriteLine(e.Data);
                }
            };

            Console.WriteLine("> tachy " + string.Join(' ', arguments.Select(QuoteForLog)));

            await StartProcessWithRetriesAsync(process);

            if (trackChildProcess)
            {
                BenchmarksEventSource.SetChildProcessId(process.Id);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();

            string output;
            lock (outputBuilder)
            {
                output = outputBuilder.ToString();
            }

            return (process.ExitCode, output);
        }

        public static void EmitMeasurements(JsonNode document, string rawJson, bool includeUncorrectedLatency)
        {
            var result = document["result"];
            if (result == null)
            {
                return;
            }

            BenchmarksEventSource.Register("tachy/requests;http/requests", Operations.Max, Operations.Sum, "Requests", "Total number of requests", "n0");
            BenchmarksEventSource.Register("tachy/badresponses;http/requests/badresponses", Operations.Max, Operations.Sum, "Bad responses", "Non-2xx or 3xx responses", "n0");
            BenchmarksEventSource.Register("tachy/errors/socketerrors;http/requests/errors", Operations.Max, Operations.Sum, "Socket errors", "Socket errors", "n0");

            BenchmarksEventSource.Register("tachy/latency/50;http/latency/50", Operations.Max, Operations.Max, "Latency 50th (ms)", "Latency 50th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/75;http/latency/75", Operations.Max, Operations.Max, "Latency 75th (ms)", "Latency 75th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/90;http/latency/90", Operations.Max, Operations.Max, "Latency 90th (ms)", "Latency 90th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/95;http/latency/95", Operations.Max, Operations.Max, "Latency 95th (ms)", "Latency 95th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/99;http/latency/99", Operations.Max, Operations.Max, "Latency 99th (ms)", "Latency 99th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/99.9;http/latency/99.9", Operations.Max, Operations.Max, "Latency 99.9th (ms)", "Latency 99.9th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/99.99;http/latency/99.99", Operations.Max, Operations.Max, "Latency 99.99th (ms)", "Latency 99.99th (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/99.999;http/latency/99.999", Operations.Max, Operations.Max, "Latency 99.999th (ms)", "Latency 99.999th (ms)", "n2");

            BenchmarksEventSource.Register("tachy/latency/mean;http/latency/mean", Operations.Max, Operations.Avg, "Mean latency (ms)", "Mean latency (ms)", "n2");
            BenchmarksEventSource.Register("tachy/latency/max;http/latency/max", Operations.Max, Operations.Max, "Max latency (ms)", "Max latency (ms)", "n2");

            BenchmarksEventSource.Register("tachy/rps/mean;http/rps/mean", Operations.Max, Operations.Sum, "Requests/sec", "Requests per second", "n0");
            BenchmarksEventSource.Register("tachy/rps/max;http/rps/max", Operations.Max, Operations.Sum, "Requests/sec (max)", "Max requests per second", "n0");
            BenchmarksEventSource.Register("tachy/throughput;http/throughput", Operations.Max, Operations.Sum, "Read throughput (MB/s)", "Read throughput (MB/s)", "n2");

            BenchmarksEventSource.Register("tachy/raw", Operations.All, Operations.All, "Raw results", "Raw results", "json");

            var metrics = ParseMetrics(result);

            BenchmarksEventSource.Measure("tachy/requests;http/requests", metrics.TotalRequests);
            BenchmarksEventSource.Measure("tachy/badresponses;http/requests/badresponses", metrics.BadResponses);
            BenchmarksEventSource.Measure("tachy/errors/socketerrors;http/requests/errors", metrics.SocketErrors);

            BenchmarksEventSource.Measure("tachy/latency/50;http/latency/50", metrics.LatencyP50Ms);
            BenchmarksEventSource.Measure("tachy/latency/75;http/latency/75", metrics.LatencyP75Ms);
            BenchmarksEventSource.Measure("tachy/latency/90;http/latency/90", metrics.LatencyP90Ms);
            BenchmarksEventSource.Measure("tachy/latency/95;http/latency/95", metrics.LatencyP95Ms);
            BenchmarksEventSource.Measure("tachy/latency/99;http/latency/99", metrics.LatencyP99Ms);
            BenchmarksEventSource.Measure("tachy/latency/99.9;http/latency/99.9", metrics.LatencyP999Ms);
            BenchmarksEventSource.Measure("tachy/latency/99.99;http/latency/99.99", metrics.LatencyP9999Ms);
            BenchmarksEventSource.Measure("tachy/latency/99.999;http/latency/99.999", metrics.LatencyP99999Ms);

            BenchmarksEventSource.Measure("tachy/latency/mean;http/latency/mean", metrics.LatencyMeanMs);
            BenchmarksEventSource.Measure("tachy/latency/max;http/latency/max", metrics.LatencyMaxMs);

            BenchmarksEventSource.Measure("tachy/rps/mean;http/rps/mean", metrics.RpsMean);
            BenchmarksEventSource.Measure("tachy/rps/max;http/rps/max", metrics.RpsMax);
            BenchmarksEventSource.Measure("tachy/throughput;http/throughput", metrics.ThroughputMBps);

            BenchmarksEventSource.Measure("tachy/raw", rawJson);

            if (metrics.ValidationErrors > 0)
            {
                BenchmarksEventSource.Register("tachy/errors/validation", Operations.Max, Operations.Sum, "Validation errors", "Response validation or hash mismatch errors", "n0");
                BenchmarksEventSource.Measure("tachy/errors/validation", metrics.ValidationErrors);
            }

            if (metrics.WsMessages > 0)
            {
                BenchmarksEventSource.Register("tachy/ws/messages", Operations.Max, Operations.Sum, "WebSocket messages", "Total WebSocket messages exchanged", "n0");
                BenchmarksEventSource.Measure("tachy/ws/messages", metrics.WsMessages);
            }

            if (metrics.SseEvents > 0)
            {
                BenchmarksEventSource.Register("tachy/sse/events", Operations.Max, Operations.Sum, "SSE events", "Total Server-Sent Events received", "n0");
                BenchmarksEventSource.Measure("tachy/sse/events", metrics.SseEvents);
            }

            if (metrics.HasGrpcCodes)
            {
                BenchmarksEventSource.Register("tachy/grpc/ok", Operations.Max, Operations.Sum, "gRPC OK", "gRPC OK (0) responses", "n0");
                BenchmarksEventSource.Register("tachy/grpc/errors", Operations.Max, Operations.Sum, "gRPC errors", "Non-OK gRPC responses", "n0");
                BenchmarksEventSource.Measure("tachy/grpc/ok", metrics.GrpcOk);
                BenchmarksEventSource.Measure("tachy/grpc/errors", metrics.GrpcErrors);
            }

            if (includeUncorrectedLatency && result["latencyUncorrected"] is JsonNode uncorrected)
            {
                BenchmarksEventSource.Register("tachy/latency/uncorrected/50", Operations.Max, Operations.Max, "Uncorrected latency 50th (ms)", "Uncorrected wire latency 50th (ms)", "n2");
                BenchmarksEventSource.Register("tachy/latency/uncorrected/99", Operations.Max, Operations.Max, "Uncorrected latency 99th (ms)", "Uncorrected wire latency 99th (ms)", "n2");
                BenchmarksEventSource.Register("tachy/latency/uncorrected/mean", Operations.Max, Operations.Avg, "Uncorrected mean latency (ms)", "Uncorrected wire mean latency (ms)", "n2");
                BenchmarksEventSource.Register("tachy/latency/uncorrected/max", Operations.Max, Operations.Max, "Uncorrected max latency (ms)", "Uncorrected wire max latency (ms)", "n2");

                BenchmarksEventSource.Measure("tachy/latency/uncorrected/50", ReadPercentileMs(uncorrected, "50"));
                BenchmarksEventSource.Measure("tachy/latency/uncorrected/99", ReadPercentileMs(uncorrected, "99"));
                BenchmarksEventSource.Measure("tachy/latency/uncorrected/mean", ReadStatMs(uncorrected, "meanNs", "mean"));
                BenchmarksEventSource.Measure("tachy/latency/uncorrected/max", ReadStatMs(uncorrected, "maxNs", "max"));
            }

            if (result["timingBreakdown"] is JsonNode timing)
            {
                if (timing["dnsNs"] != null)
                {
                    BenchmarksEventSource.Register("tachy/timing/dns", Operations.Max, Operations.Avg, "DNS latency (ms)", "DNS resolution latency (ms)", "n2");
                    BenchmarksEventSource.Measure("tachy/timing/dns", timing["dnsNs"].GetValue<double>() / 1_000_000.0);
                }

                EmitPhaseTiming(timing["connect"], "tachy/timing/connect/mean", "Connect latency (ms)", "Mean TCP connect latency (ms)");
                EmitPhaseTiming(timing["tls"], "tachy/timing/tls/mean", "TLS latency (ms)", "Mean TLS/QUIC handshake latency (ms)");
                EmitPhaseTiming(timing["ttfb"], "tachy/timing/ttfb/mean", "TTFB latency (ms)", "Mean time to first byte (ms)");
                EmitPhaseTiming(timing["transfer"], "tachy/timing/transfer/mean", "Transfer latency (ms)", "Mean body transfer latency (ms)");
            }

            if (result["checks"] is JsonArray checks && checks.Count > 0)
            {
                long passed = 0;
                long failed = 0;
                foreach (var check in checks)
                {
                    passed += GetLong(check, "passed");
                    failed += GetLong(check, "failed");
                }

                BenchmarksEventSource.Register("tachy/checks/passed", Operations.Max, Operations.Sum, "Checks passed", "Total Lua checks passed", "n0");
                BenchmarksEventSource.Register("tachy/checks/failed", Operations.Max, Operations.Sum, "Checks failed", "Total Lua checks failed", "n0");
                BenchmarksEventSource.Measure("tachy/checks/passed", passed);
                BenchmarksEventSource.Measure("tachy/checks/failed", failed);
            }
        }

        private static void EmitPhaseTiming(JsonNode phaseNode, string metricName, string shortDesc, string longDesc)
        {
            if (phaseNode == null)
            {
                return;
            }

            BenchmarksEventSource.Register(metricName, Operations.Max, Operations.Avg, shortDesc, longDesc, "n2");
            BenchmarksEventSource.Measure(metricName, ReadStatMs(phaseNode, "meanNs", "mean"));
        }

        public sealed class TachyMetrics
        {
            public long TotalRequests { get; set; }
            public long BadResponses { get; set; }
            public long SocketErrors { get; set; }
            public long ValidationErrors { get; set; }
            public double LatencyP50Ms { get; set; }
            public double LatencyP75Ms { get; set; }
            public double LatencyP90Ms { get; set; }
            public double LatencyP95Ms { get; set; }
            public double LatencyP99Ms { get; set; }
            public double LatencyP999Ms { get; set; }
            public double LatencyP9999Ms { get; set; }
            public double LatencyP99999Ms { get; set; }
            public double LatencyMeanMs { get; set; }
            public double LatencyMaxMs { get; set; }
            public double RpsMean { get; set; }
            public double RpsMax { get; set; }
            public double ThroughputMBps { get; set; }
            public long WsMessages { get; set; }
            public long SseEvents { get; set; }
            public bool HasGrpcCodes { get; set; }
            public long GrpcOk { get; set; }
            public long GrpcErrors { get; set; }
        }

        public static TachyMetrics ParseMetrics(JsonNode result)
        {
            var req1xx = GetLong(result, "req1xx");
            var req2xx = GetLong(result, "req2xx");
            var req3xx = GetLong(result, "req3xx");
            var req4xx = GetLong(result, "req4xx");
            var req5xx = GetLong(result, "req5xx");
            var others = GetLong(result, "others");

            long socketErrors = 0;
            if (result["errors"] is JsonArray errors)
            {
                foreach (var err in errors)
                {
                    socketErrors += GetLong(err, "count");
                }
            }

            var total = req1xx + req2xx + req3xx + req4xx + req5xx + others;
            var nonSocketOthers = Math.Max(0L, others - socketErrors);
            var badResponses = req1xx + req4xx + req5xx + nonSocketOthers;

            var latency = result["latency"];
            var rps = result["rps"];

            double bytesPerSecond = 0;
            var timeTakenSeconds = GetDouble(result, "timeTakenSeconds");
            if (result["throughputBytesPerSec"] != null)
            {
                bytesPerSecond = GetDouble(result, "throughputBytesPerSec");
            }
            else if (timeTakenSeconds > 0)
            {
                bytesPerSecond = GetLong(result, "bytesRead") / timeTakenSeconds;
            }

            var metrics = new TachyMetrics
            {
                TotalRequests = total,
                BadResponses = badResponses,
                SocketErrors = socketErrors,
                ValidationErrors = GetLong(result, "validationErrors") + GetLong(result, "hashMismatches"),
                LatencyP50Ms = ReadPercentileMs(latency, "50"),
                LatencyP75Ms = ReadPercentileMs(latency, "75"),
                LatencyP90Ms = ReadPercentileMs(latency, "90"),
                LatencyP95Ms = ReadPercentileMs(latency, "95"),
                LatencyP99Ms = ReadPercentileMs(latency, "99"),
                LatencyP999Ms = ReadPercentileMs(latency, "99.9"),
                LatencyP9999Ms = ReadPercentileMs(latency, "99.99"),
                LatencyP99999Ms = ReadPercentileMs(latency, "99.999"),
                LatencyMeanMs = ReadStatMs(latency, "meanNs", "mean"),
                LatencyMaxMs = ReadStatMs(latency, "maxNs", "max"),
                RpsMean = GetDouble(rps, "mean"),
                RpsMax = GetDouble(rps, "max"),
                ThroughputMBps = bytesPerSecond / 1024.0 / 1024.0,
                WsMessages = GetLong(result, "wsMessages"),
                SseEvents = GetLong(result, "sseEvents"),
            };

            if (result["grpcCodes"] is JsonObject grpcCodes && grpcCodes.Count > 0)
            {
                metrics.HasGrpcCodes = true;
                foreach (var kvp in grpcCodes)
                {
                    var count = kvp.Value?.GetValue<long>() ?? 0;
                    if (string.Equals(kvp.Key, "OK", StringComparison.OrdinalIgnoreCase) || kvp.Key == "0")
                    {
                        metrics.GrpcOk += count;
                    }
                    else
                    {
                        metrics.GrpcErrors += count;
                    }
                }
            }

            return metrics;
        }

        private static double ReadPercentileMs(JsonNode latencyNode, string percentile)
        {
            if (latencyNode == null)
            {
                return 0;
            }

            if (latencyNode["percentilesNs"]?[percentile] is JsonNode nsNode)
            {
                return nsNode.GetValue<double>() / 1_000_000.0;
            }

            if (latencyNode["percentiles"]?[percentile] is JsonNode usNode)
            {
                return usNode.GetValue<double>() / 1_000.0;
            }

            return 0;
        }

        private static double ReadStatMs(JsonNode latencyNode, string nsField, string usField)
        {
            if (latencyNode == null)
            {
                return 0;
            }

            if (latencyNode[nsField] is JsonNode nsNode)
            {
                return nsNode.GetValue<double>() / 1_000_000.0;
            }

            if (latencyNode[usField] is JsonNode usNode)
            {
                return usNode.GetValue<double>() / 1_000.0;
            }

            return 0;
        }

        private static long GetLong(JsonNode node, string property)
        {
            return node?[property]?.GetValue<long>() ?? 0;
        }

        private static double GetDouble(JsonNode node, string property)
        {
            return node?[property]?.GetValue<double>() ?? 0;
        }

        public static async Task MeasureFirstRequest(ParsedArguments parsed)
        {
            var url = parsed.TargetUrl;

            if (string.IsNullOrEmpty(url))
            {
                Console.WriteLine("URL not found, skipping first request");
                return;
            }

            if (parsed.IsWebSocket || parsed.IsGrpc || parsed.UsesUnixSocket || parsed.ProtocolFlag == "--http3")
            {
                Console.WriteLine("Skipping first request probe for non-standard HTTP/1.1-2 protocol");
                return;
            }

            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Non-HTTP URL, skipping first request");
                return;
            }

            using var cts = new CancellationTokenSource(30000);
            using var httpMessage = new HttpRequestMessage(HttpMethod.Get, url);

            if (parsed.ProtocolFlag == "--h2c" ||
                (parsed.ProtocolFlag == "--http2" && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                httpMessage.Version = HttpVersion.Version20;
                httpMessage.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            }
            else if (parsed.ProtocolFlag == "--http2")
            {
                httpMessage.Version = HttpVersion.Version20;
                httpMessage.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            }

            var stopwatch = Stopwatch.StartNew();

            try
            {
                var completionOption = parsed.IsSse
                    ? HttpCompletionOption.ResponseHeadersRead
                    : HttpCompletionOption.ResponseContentRead;

                using (var response = await _benchmarkHttpClient.SendAsync(httpMessage, completionOption, cts.Token))
                {
                    var elapsed = stopwatch.ElapsedMilliseconds;
                    Console.WriteLine($"{elapsed} ms");

                    BenchmarksEventSource.Register("http/firstrequest", Operations.Max, Operations.Max, "First Request (ms)", "Time to first request in ms", "n0");
                    BenchmarksEventSource.Measure("http/firstrequest", elapsed);
                }
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("A timeout occurred while measuring the first request");
            }
            catch (HttpRequestException)
            {
                Console.WriteLine("A connection exception occurred while measuring the first request");
            }
            catch (Exception e)
            {
                Console.WriteLine("An unexpected exception occurred while measuring the first request:");
                Console.WriteLine(e.ToString());
            }
        }

        private static async Task<string> DownloadToTempFileAsync(string url)
        {
            Console.WriteLine($"Downloading file {url}");
            var extension = "";
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                extension = Path.GetExtension(uri.AbsolutePath);
            }

            var tempFile = Path.Combine(Path.GetTempPath(), $"tachy-dl-{Guid.NewGuid():N}{extension}");

            using (var downloadStream = await _httpClient.GetStreamAsync(url))
            using (var fileStream = File.Create(tempFile))
            {
                await downloadStream.CopyToAsync(fileStream);
            }

            return tempFile;
        }

        private static void CleanTempFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch
            {
            }
        }

        private static async Task StartProcessWithRetriesAsync(Process process)
        {
            for (var i = 0; i < 3; i++)
            {
                try
                {
                    process.Start();
                    return;
                }
                catch (Exception e) when (i < 2)
                {
                    await Task.Delay(500);
                    Console.WriteLine("Error, retrying: " + e.Message);
                }
            }
        }

        public static string ExtractJsonPayload(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            var startIndex = output.IndexOf('{');
            var endIndex = output.LastIndexOf('}');
            if (startIndex < 0 || endIndex < startIndex)
            {
                return null;
            }

            return output.Substring(startIndex, endIndex - startIndex + 1);
        }

        public static bool IsZeroDuration(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return true;
            }

            var trimmed = value.Trim().ToLowerInvariant();
            if (trimmed is "0" or "0s" or "0ms" or "0us" or "0ns" or "0m" or "0h")
            {
                return true;
            }

            return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) && numeric <= 0;
        }

        public static string FormatDuration(string value)
        {
            var trimmed = value.Trim();
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                return trimmed + "s";
            }

            return trimmed;
        }

        private static async Task<string> ResolveVersionAsync(string version)
        {
            var normalized = NormalizeVersion(version);
            if (!string.Equals(normalized, "latest", StringComparison.OrdinalIgnoreCase))
            {
                return normalized;
            }

            const string latestUrl = "https://github.com/sebastienros/tachy/releases/latest";
            using var request = new HttpRequestMessage(HttpMethod.Head, latestUrl);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var resolved = ParseTagFromReleaseUri(response.RequestMessage?.RequestUri);
            if (string.IsNullOrEmpty(resolved))
            {
                Console.WriteLine($"Could not resolve latest tachy release tag from {latestUrl}");
                return null;
            }

            return resolved;
        }

        public static string ParseTagFromReleaseUri(Uri uri)
        {
            if (uri == null)
            {
                return null;
            }

            const string marker = "/releases/tag/";
            var path = uri.AbsolutePath;
            var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return null;
            }

            var tag = path.Substring(idx + marker.Length).Trim('/');
            return string.IsNullOrEmpty(tag) ? null : tag;
        }

        public static string NormalizeVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return DefaultTachyVersion;
            }

            var trimmed = version.Trim();
            return char.IsDigit(trimmed[0]) ? "v" + trimmed : trimmed;
        }

        private static bool IsHttpUrl(string value)
        {
            return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        private static string QuoteForLog(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Contains(' ') || s.Contains('"'))
            {
                return "\"" + s.Replace("\"", "\\\"") + "\"";
            }

            return s;
        }
    }
}
