// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Xml.XPath;
using Azure.Core;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Azure.Relay;
using Microsoft.Crank.Agent.MachineCounters;
using Microsoft.Crank.EventSources;
using Microsoft.Crank.Models;
using Microsoft.Crank.Models.Security;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tools.Trace;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Identity.Client;
using NuGet.Versioning;
using Passerelle;
using Repository;
using Serilog;
using Serilog.Events;
using Serilog.Sinks.SystemConsole.Themes;
using OperatingSystem = Microsoft.Crank.Models.OperatingSystem;

namespace Microsoft.Crank.Agent
{
    public class Startup
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            IncludeFields = true,
            Converters = { new ObjectJsonConverter() }
        };
        private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
        private static readonly JsonDocumentOptions JsonParseOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        private static readonly string DefaultTargetFramework = "net8.0";
        private static readonly string DefaultChannel = "current";
        private const string DefaultFeedTargetFramework = "11.0";
        private const int CommitHashLength = 12;
        private const string DncengPublicPackagingUrl = "https://pkgs.dev.azure.com/dnceng/public/_packaging";
        private const string DotnetPublicFeedName = "dotnet-public";

        private const string PerfViewVersion = "v3.1.17"; // https://github.com/microsoft/perfview/releases
        private const string UltraVersion = "1.3.0"; // https://github.com/xoofx/ultra/releases

        private enum LatestVersionSource
        {
            // Use the current version from the official release metadata.
            Current,

            // Find the highest matching package version in the version-specific NuGet flat-container feed.
            FlatContainer,

            // Use the coherent runtime and ASP.NET Core versions recorded in the SDK's daily productCommit file.
            ProductCommit
        }

        private sealed record SupportedDotNetVersion(string Version, LatestVersionSource LatestVersionSource);

        // LatestVersionSource controls "Latest" resolution for the runtime and ASP.NET Core only.
        // SDK "Latest" and "Edge" use productCommit (except the temporary net11.0 "Latest" pins below),
        // while runtime and ASP.NET Core "Edge"
        // always use the flat-container feed. The per-version values preserve the existing behavior:
        // - 12.0, 11.0, and 10.0 use productCommit so "Latest" selects the coherent versions from the daily SDK.
        // - 9.0 uses the flat container so "Latest" selects the highest published package version.
        // - 8.0 uses the current version from release metadata; it previously fell back to "Current".
        private static readonly SupportedDotNetVersion[] _supportedDotNetVersions =
        [
            new("12.0", LatestVersionSource.ProductCommit),
            new("11.0", LatestVersionSource.ProductCommit),
            new("10.0", LatestVersionSource.ProductCommit),
            new("9.0", LatestVersionSource.FlatContainer),
            new("8.0", LatestVersionSource.Current)
        ];

        private static readonly Dictionary<string, SupportedDotNetVersion> _supportedDotNetVersionsByVersion =
            _supportedDotNetVersions.ToDictionary(version => version.Version);

        // dotnet-trace CLI version pinned for the `DotNetTraceCollectMode=collect`
        // and `DotNetTraceCollectMode=collect-linux` paths. Must:
        //  - Exist on the dnceng public dotnet-tools feed (the agent passes
        //    `--configfile` below; nuget.org tops out at 9.0.661903 today
        //    and does NOT carry the 10.x line that ships `collect-linux`).
        //  - Be a single-file managed tool packaged under `tools/net8.0/any/`
        //    so it works on the cobalt-hosted aarch64 host (no native bits
        //    needed; the verified package layout is RID-agnostic).
        //  - Contain the `collect-linux` verb. (First added Oct 2025.)
        //  - Contain dotnet/diagnostics#5771 ("Fix no-tty crash with console
        //    capability aware ProgressWriter") AND #5745 ("Handle redirected
        //    input/output in collect-linux"). Earlier builds crash with
        //    `SetCursorPosition(0, -1)` when stdout is redirected (which is
        //    always the case when crank spawns the tool).
        // 10.0.721401 (tag v10.0.721401 on dotnet/diagnostics release/stable,
        // commit 3f576a7) is the latest stable release that satisfies all four.
        // When bumping, re-verify all four.
        private const string DotnetTraceVersion = "10.0.721401";

        // dnceng public dotnet-tools feed. We pull dotnet-trace from here
        // because nuget.org currently tops out at 9.0.661903 and doesn't
        // carry the 10.x line that ships `collect-linux`. The agent writes
        // a hermetic NuGet.config pointing here and passes `--configfile`
        // to `dotnet tool install` so the install works even when the host
        // has package-source-mapping configured (which makes a bare
        // `--add-source` fail with "cannot be combined").
        private static readonly string DotnetToolsFeedUrl = GetNuGetFeedUrl("dotnet-tools");

        private static readonly HttpClient _httpClient;
        private static readonly HttpClientHandler _httpClientHandler;
        private static readonly HttpClient _benchmarkHttpClient;

        // Sources of dotnet-install scripts are in https://github.com/dotnet/install-scripts/
        private static readonly string _dotnetInstallShUrl = "https://dot.net/v1/dotnet-install.sh";
        private static readonly string _dotnetInstallPs1Url = "https://dot.net/v1/dotnet-install.ps1";
        private static readonly string _perfviewUrl = $"https://github.com/Microsoft/perfview/releases/download/{PerfViewVersion}/PerfView.exe";
        private static readonly string _ultraUrl = $"{DncengPublicPackagingUrl}/{DotnetPublicFeedName}/nuget/v3/flat2/ultra/{UltraVersion}/ultra.{UltraVersion}.nupkg";

        private static TimeSpan _latestProductVersionsCacheDuration = TimeSpan.FromDays(1);

        // The following files contains the latest coherently built versions, e.g.,
        // {
        //   "runtime": { "commit": "d3981726bc8b0e179db50301daf9f22d42393096", "version": "9.0.0" },
        //   "aspnetcore": { "commit": "1e7a7af6d2417242b244d2a0f4f23fcce8e88d2f", "version": "9.0.0" },
        //   "windowsdesktop": { "commit": "5307f2abc4387e29964c6f46cb1f63cfdc218602", "version": "9.0.0" },
        //   "sdk": { "commit": "71ca55412ce46d108ad929c79a5c3c48adea0662", "version": "9.0.100-rtm.24517.5" }
        // }

        // Patch versions branding of the SDK doesn't matter (1xx, 2xx, 3xx), as they all contain the same runtimes and tools, it's only
        // a matter for Visual Studio installations.

        private static TimeSpan _aspnetSdkVersionCacheDuration = TimeSpan.FromDays(1);
        private const string _aspnetSdkVersionUrl = "https://raw.githubusercontent.com/dotnet/aspnetcore/main/global.json";

        private static readonly string[] _runtimeFeedUrls = _supportedDotNetVersions
            .Select(version => GetNuGetFlatContainerUrl(GetFeedName(version)))
            .Append(GetNuGetFlatContainerUrl(DotnetPublicFeedName))
            .ToArray();

        // Build Cache Service configuration
        private static string _buildCacheBaseUrl = "https://pvscmdupload.z22.web.core.windows.net";
        private static bool _buildCacheEnabled = true;

        // Reuse marker persisted in the (reusable) build temp dir so a reuseBuild cache hit — which skips
        // the whole build+BCS-resolution step — can still re-resolve current shas and refresh/re-attach the
        // persistent BCS dotnet home instead of silently running the feed runtime.
        private const string BuildCacheBuildMetaFileName = ".bcs-build-meta.json";

        // Cached lists of SDKs and runtimes already installed
        private static readonly HashSet<string> _installedAspNetRuntimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _installedDotnetRuntimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _installedDesktopRuntimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _ignoredDesktopRuntimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _installedSdks = new(StringComparer.OrdinalIgnoreCase);

        private static readonly string[] _ignoredSymbolsExtensions = [".dbg", ".pdb"];
        private const string _defaultUrl = "http://*:5010";
        private static readonly string _defaultHostname = Dns.GetHostName();
        private static string _perfviewPath;
        private static string _ultraPath;
        private static string _dotnetTracePath;
        private static string _dotnetInstallPath;
        private static string _localUrl;
        private static Uri _relayAddress;
        private const long MaxRequestBodySize = 10L * 1024 * 1024 * 1024;

        private static readonly IJobRepository _jobs = new InMemoryJobRepository();
        private static string _rootTempDir;

        private static string _buildPath;
        private static string _dotnethome;
        private static bool _cleanup = true;
        private static Process perfCollectProcess;
        private static readonly object _synLock = new();
        private static object _consoleLock = new();
        private static MemoryCache _fileContentCache = new(new MemoryCacheOptions { SizeLimit = 10_000_000 });

        private static Task dotnetTraceTask;
        private static ManualResetEvent dotnetTraceManualReset;

        private static Task profileTask;
        private static ManualResetEvent profileManualReset;

        public static OperatingSystem OperatingSystem { get; }
        public static string Hardware { get; private set; }
        public static string HardwareVersion { get; private set; }

        public static TimeSpan DriverTimeout = TimeSpan.FromSeconds(10);
        public static TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
        public static TimeSpan DefaultBuildTimeout = TimeSpan.FromMinutes(10);
        public static TimeSpan DeletedTimeout = TimeSpan.FromHours(18);
        public static TimeSpan CollectTimeout = TimeSpan.FromMinutes(5);
        public static CancellationTokenSource _processJobsCts;
        public static Task _processJobsTask;

        public static CGroup CGroupVersion { get; private set; }

        private static string _startPerfviewArguments;

        private static CertificateOptions _certificateOptions;
        private static ManagedIdentityOptions _managedIdentityOptions;

        private static CommandOption
            _relayConnectionStringOption,
            _relayPathOption,
            _relayEnableHttpOption,
            _runAsService,
            _logPath,
            _certPath,
            _certPassword,
            _certClientId,
            _certTenantId,
            _certThumbprint,
            _certSniAuth,
            _managedIdentityClientId
            ;

        internal static Serilog.Core.Logger Logger { get; private set; }

        private static readonly string[] _powershellCommands = ["pwsh", "powershell"];
        private static string _pwsh;

        static Startup()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                OperatingSystem = OperatingSystem.Linux;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                OperatingSystem = OperatingSystem.Windows;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                OperatingSystem = OperatingSystem.OSX;
            }
            else
            {
                throw new InvalidOperationException($"Invalid OSPlatform: {RuntimeInformation.OSDescription}");
            }

            _httpClientHandler = new HttpClientHandler();
            _httpClientHandler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

            _httpClient = new HttpClient(_httpClientHandler);

            // Only benchmark targets may use self-signed certificates, not artifact downloads.
            _benchmarkHttpClient = new HttpClient(new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
        }

        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllersWithViews().AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                options.JsonSerializerOptions.NumberHandling |= JsonNumberHandling.AllowNamedFloatingPointLiterals;
            });
            services.AddSingleton(_jobs);
            services.AddSerilog();
        }

        public void Configure(IApplicationBuilder app, IHostApplicationLifetime hostApplicationLifetime)
        {
            hostApplicationLifetime.ApplicationStopping.Register(OnShutdown);

            app.UseRouting();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("jobs/{id}/state", JobsApis.GetState);
                endpoints.MapGet("jobs/{id}/touch", JobsApis.GetTouch);

                endpoints.MapDefaultControllerRoute();
            });
        }

        public static int Main(string[] args)
        {
            // Prevent unhandled exceptions in the benchmarked apps from displaying a popup that would block
            // the main process on Windows
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                SetErrorMode(ErrorModes.SEM_NONE);
            }

            var app = new CommandLineApplication()
            {
                Name = "crank-agent",
                FullName = "Crank Benchmarks Agent",
                Description = "The Crank agent runs jobs sent from Crank controllers.",
                OptionsComparison = StringComparison.OrdinalIgnoreCase
            };

            app.HelpOption("-?|-h|--help");

            var urlOption = app.Option("-u|--url", $"URL for Rest APIs.  Default is '{_defaultUrl}'.", CommandOptionType.SingleValue);
            var hostnameOption = app.Option("-n|--hostname", $"Hostname for benchmark server.  Default is '{_defaultHostname}'.", CommandOptionType.SingleValue);
            var dockerHostnameOption = app.Option("-nd|--docker-hostname", $"Hostname for benchmark server when running Docker on a different hostname.", CommandOptionType.SingleValue);
            var hardwareOption = app.Option("--hardware", "Hardware descriptor.", CommandOptionType.SingleValue);
            var dotnethomeOption = app.Option("--dotnethome", "Folder to reuse for sdk and runtime installs.", CommandOptionType.SingleValue);
            _relayConnectionStringOption = app.Option("--relay", "Connection string or environment variable name of the Azure Relay Hybrid Connection to listen to. e.g., Endpoint=sb://mynamespace.servicebus.windows.net;...", CommandOptionType.SingleValue);
            _relayPathOption = app.Option("--relay-path", "The hybrid connection name used to bind this agent. If not set the --relay argument must contain 'EntityPath={name}'", CommandOptionType.SingleValue);
            _relayEnableHttpOption = app.Option("--relay-enable-http", "Activates the HTTP port even if Azure Relay is used.", CommandOptionType.NoValue);
            var hardwareVersionOption = app.Option("--hardware-version", "Hardware version (e.g, D3V2, Z420, ...).", CommandOptionType.SingleValue);
            var noCleanupOption = app.Option("--no-cleanup", "Don't kill processes or delete temp directories.", CommandOptionType.NoValue);
            var buildPathOption = app.Option("--build-path", "The path where applications are built.", CommandOptionType.SingleValue);
            var buildTimeoutOption = app.Option("--build-timeout", "Maximum duration of build task in minutes. Default 10 minutes.", CommandOptionType.SingleValue);
            _runAsService = app.Option("--service", "If specified, runs crank-agent as a service", CommandOptionType.NoValue);
            _logPath = app.Option("--log-path", "The path where the logs are written. Directory must exists.", CommandOptionType.SingleValue);
            _certClientId = app.Option("--cert-client-id", "Service principal client id for cert based auth", CommandOptionType.SingleValue);
            _certTenantId = app.Option("--cert-tenant-id", "Service principal tenant id for cert based auth", CommandOptionType.SingleValue);
            _certThumbprint = app.Option("--cert-thumbprint", "Thumbprint for cert", CommandOptionType.SingleValue);
            _certPath = app.Option("--cert-path", "Location of the certificate to be used for auth.", CommandOptionType.SingleValue);
            _certPassword = app.Option("--cert-pwd", "Password of the certificate to be used for auth.", CommandOptionType.SingleValue);
            _certSniAuth = app.Option("--cert-sni", "Enable subject name / issuer based authentication (SNI).", CommandOptionType.NoValue);
            _managedIdentityClientId = app.Option("--mi-client-id", "Client ID of the user-assigned managed identity to use for authentication.", CommandOptionType.SingleValue);

            var buildCacheBaseUrlOption = app.Option("--build-cache-base-url", $"Base URL for Build Cache Service blob storage. Default is '{_buildCacheBaseUrl}'.", CommandOptionType.SingleValue);
            var buildCacheDisabledOption = app.Option("--build-cache-disabled", "Disable Build Cache Service integration.", CommandOptionType.NoValue);

            app.OnExecute(() =>
            {
                var logConf = new LoggerConfiguration()
                 .MinimumLevel.Information()
                 .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                 .Enrich.FromLogContext()
                 .WriteTo.Console(theme: AnsiConsoleTheme.Code);

                if (buildCacheBaseUrlOption.HasValue())
                {
                    _buildCacheBaseUrl = buildCacheBaseUrlOption.Value();
                }

                if (buildCacheDisabledOption.HasValue())
                {
                    _buildCacheEnabled = false;
                }

                if (_runAsService.HasValue() && OperatingSystem != OperatingSystem.Windows)
                {
                    throw new PlatformNotSupportedException($"--service is only available on Windows");
                }

                if (_certThumbprint.HasValue() || _certPath.HasValue())
                {
                    if (!_certClientId.HasValue() || !_certTenantId.HasValue())
                    {
                        Console.WriteLine("If using cert based auth, must provide client id, tenant id, and either a thumbprint or certificate path.");
                    }

                    _certificateOptions = new CertificateOptions(_certClientId.Value(), _certTenantId.Value(), _certThumbprint.Value(), _certPath.Value(), _certPassword.Value(), _certSniAuth.HasValue());
                }

                if (_managedIdentityClientId.HasValue())
                {
                    _managedIdentityOptions = new ManagedIdentityOptions(_managedIdentityClientId.Value());
                }

                if (_logPath.HasValue())
                {
                    var logPath = _logPath.Value();
                    if (!Directory.Exists(logPath))
                    {
                        throw new DirectoryNotFoundException($"Invalid --log-path argument, the directory {logPath} must exists");
                    }
                    logConf = logConf.WriteTo.File(Path.Combine(logPath, "crank-agent-log.txt"), rollingInterval: RollingInterval.Day);
                }

                Logger = logConf.CreateLogger();

                if (noCleanupOption.HasValue())
                {
                    _cleanup = false;
                }

                if (hardwareVersionOption.HasValue() && !string.IsNullOrWhiteSpace(hardwareVersionOption.Value()))
                {
                    HardwareVersion = hardwareVersionOption.Value();
                }
                else
                {
                    HardwareVersion = "Unspecified";
                }

                if (hardwareOption.HasValue())
                {
                    Hardware = hardwareOption.Value();
                }
                else
                {
                    Hardware = "Unspecified";
                }

                if (buildTimeoutOption.HasValue())
                {
                    if (int.TryParse(buildTimeoutOption.Value(), out var buildTimeout))
                    {
                        DefaultBuildTimeout = TimeSpan.FromMinutes(buildTimeout);
                    }
                }

                if (!buildPathOption.HasValue())
                {
                    // If no custom build path is provided, use the current user's temp dir
                    _buildPath = Path.Combine(Path.GetTempPath(), "benchmarks-agent");
                }
                else
                {
                    _buildPath = buildPathOption.Value();
                }

                if (!Directory.Exists(_buildPath))
                {
                    Directory.CreateDirectory(_buildPath);
                }

                var url = urlOption.HasValue() ? urlOption.Value() : _defaultUrl;

                var hostname = hostnameOption.HasValue() ? hostnameOption.Value() : _defaultHostname;
                var dockerHostname = dockerHostnameOption.HasValue() ? dockerHostnameOption.Value() : hostname;

                if (dotnethomeOption.HasValue())
                {
                    InitializeDotnetHome(dotnethomeOption.Value());
                }

                // Check if Powershell or Powershell Core is installed
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    foreach (var command in _powershellCommands)
                    {
                        var result = ProcessUtil.RunAsync(command, "-help",
                            log: false,
                            throwOnError: false
                        ).GetAwaiter().GetResult();

                        if (result.ExitCode == 0)
                        {
                            _pwsh = command;
                            break;
                        }
                    }

                    if (string.IsNullOrEmpty(_pwsh))
                    {
                        throw new InvalidOperationException("PowerShell executable not found. Please ensure it is installed and available in the PATH.");
                    }
                }

                return Run(url, hostname, dockerHostname).Result;
            });

            return app.Execute(args);
        }

        private static void ConfigureWebHost(IWebHostBuilder builder, string url)
        {
            builder.UseKestrel()
                .ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxRequestBodySize)
                .UseStartup<Startup>()
                .UseUrls(url);

            if (_relayConnectionStringOption.HasValue())
            {
                void ConfigureRelay(RelayOptions options)
                {
                    var relayConnectionString = _relayConnectionStringOption.Value();

                    relayConnectionString = Environment.GetEnvironmentVariable(relayConnectionString) ?? relayConnectionString;

                    TokenProvider tokenProvider = null;

                    if (_managedIdentityOptions != null)
                    {
                        var credentials = _managedIdentityOptions.GetManagedIdentityCredential();

                        tokenProvider = TokenProvider.CreateAzureActiveDirectoryTokenProvider(
                            async (audience, authority, state) =>
                            {
                                try
                                {
                                    var token = (await credentials.GetTokenAsync(new TokenRequestContext([$"{audience}/.default"]))).Token;
                                    Log.Info("Authentication with managed identity successful.");
                                    return token;
                                }
                                catch (Exception e)
                                {
                                    Log.Error(e, "Failed to get token with managed identity");
                                    throw;
                                }
                            }, null);
                    }
                    else if (_certificateOptions != null)
                    {
                        var credentials = _certificateOptions.GetClientCertificateCredential();

                        tokenProvider = TokenProvider.CreateAzureActiveDirectoryTokenProvider(
                            async (audience, authority, state) =>
                            {
                                try
                                {
                                    var token = (await credentials.GetTokenAsync(new TokenRequestContext([$"{audience}/.default"]))).Token;
                                    Log.Info("Authentication to the service principal successful.");
                                    return token;
                                }
                                catch (Exception e)
                                {
                                    Log.Error(e, "Failed to get token");
                                    throw;

                                }
                            }, $"https://login.microsoftonline.com/{_certificateOptions.TenantId}");
                    }

                    _relayAddress = ConfigureRelayOptions(options, relayConnectionString, _relayPathOption.Value(), tokenProvider);
                }

                if (_relayEnableHttpOption.HasValue())
                {
                    builder.AddPasserelle(ConfigureRelay);
                }
                else
                {
                    builder.UsePasserelle(ConfigureRelay);
                }
            }
        }

        internal static Uri ConfigureRelayOptions(RelayOptions options, string connectionString, string entityPath, TokenProvider tokenProvider)
        {
            var rcsb = new RelayConnectionStringBuilder(connectionString);

            if (!String.IsNullOrEmpty(entityPath))
            {
                rcsb.EntityPath = entityPath;
            }

            var address = new Uri(rcsb.Endpoint, rcsb.EntityPath);

            // Entra credentials take precedence over SAS credentials, as in the previous adapter.
            if (tokenProvider != null)
            {
                options.Address = address;
                options.TokenProvider = tokenProvider;
            }
            else
            {
                options.ConnectionString = rcsb.ToString();
            }

            options.MaxRequestBodySize = MaxRequestBodySize;

            return address;
        }

        private static async Task<int> Run(string url, string hostname, string dockerHostname)
        {
            using var logger = Logger;
            var builder = new HostBuilder()
                .ConfigureWebHost(webHostBuilder => ConfigureWebHost(webHostBuilder, url));

            if (_runAsService.HasValue() && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                builder.UseWindowsService();
            }

            using var host = builder.Build();

            // Make sure the server is started before accepting new jobs.
            await host.StartAsync();

            var serverAddressFeature = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();

            if (serverAddressFeature is not null)
            {
                _localUrl = serverAddressFeature.Addresses.First();
            }
            else if (_relayAddress is not null)
            {
                _localUrl = _relayAddress.AbsoluteUri;
            }

            // If the url contains Kestrel mappings use '127.0.0.1' instead
            _localUrl = _localUrl
                .Replace("*", "127.0.0.1")
                .Replace("0.0.0.0", "127.0.0.1")
                .Replace("[::]", "127.0.0.1")
                ;

            var hostTask = host.WaitForShutdownAsync();

            var version = typeof(Startup).GetTypeInfo().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            Log.Info($"Crank Agent version {version}");
            Log.Info($"Starting agent on {url}...");

            _processJobsCts = new CancellationTokenSource();
            _processJobsTask = ProcessJobs(hostname, dockerHostname, _processJobsCts.Token);

            var completedTask = await Task.WhenAny(hostTask, _processJobsTask);

            // Propagate exception (and exit process) if either task faulted
            await completedTask;

            // Host exited normally, so cancel job processor
            _processJobsCts.Cancel();
            await _processJobsTask;

            return 0;
        }

        private static void InitializeDotnetHome(string dotnethome)
        {
            if (String.IsNullOrEmpty(dotnethome))
            {
                return;
            }

            if (!Directory.Exists(dotnethome))
            {
                Directory.CreateDirectory(dotnethome);
            }

            Log.Info($"Using existing dotnet home folder: {dotnethome}");

            var sdkLocation = Path.Combine(dotnethome, "sdk");

            if (Directory.Exists(sdkLocation))
            {
                foreach (var sdkFolder in Directory.GetDirectories(sdkLocation))
                {
                    var sdkVersion = new DirectoryInfo(sdkFolder).Name;
                    _installedSdks.Add(sdkVersion);
                    Log.Info($"Found sdk {sdkVersion}");
                }
            }

            var runtimeLocation = Path.Combine(dotnethome, "shared", "Microsoft.NETCore.App");

            if (Directory.Exists(runtimeLocation))
            {
                foreach (var runtimeFolder in Directory.GetDirectories(runtimeLocation))
                {
                    var runtimeVersion = new DirectoryInfo(runtimeFolder).Name;
                    _installedDotnetRuntimes.Add(runtimeVersion);
                    Log.Info($"Found runtime {runtimeVersion}");
                }
            }

            var aspnetLocation = Path.Combine(dotnethome, "shared", "Microsoft.AspNetCore.App");

            if (Directory.Exists(aspnetLocation))
            {
                foreach (var aspnetFolder in Directory.GetDirectories(aspnetLocation))
                {
                    var aspnetVersion = new DirectoryInfo(aspnetFolder).Name;
                    _installedAspNetRuntimes.Add(aspnetVersion);
                    Log.Info($"Found aspnet {aspnetVersion}");
                }
            }

            var desktopLocation = Path.Combine(dotnethome, "shared", "Microsoft.WindowsDesktop.App");

            if (Directory.Exists(desktopLocation))
            {
                foreach (var windowsFolder in Directory.GetDirectories(desktopLocation))
                {
                    var desktopVersion = new DirectoryInfo(windowsFolder).Name;
                    _installedDesktopRuntimes.Add(desktopVersion);
                    Log.Info($"Found desktop {desktopVersion}");
                }
            }

            _dotnethome = dotnethome;
        }

        private static async Task ProcessJobs(string hostname, string dockerHostname, CancellationToken cancellationToken)
        {
            try
            {
                CreateTemporaryFolders();

                Log.Info($"Agent ready, waiting for jobs...");

                while (!cancellationToken.IsCancellationRequested)
                {
                    string runId = null;

                    // Lookup expired jobs
                    var expiredJobs = _jobs.GetAll().Where(j => j.State == JobState.Deleted && DateTime.UtcNow - j.LastDriverCommunicationUtc > DeletedTimeout);

                    foreach (var expiredJob in expiredJobs)
                    {
                        Log.Info($"Removing expired job {expiredJob.Id}");
                        _jobs.Remove(expiredJob.Id);
                    }

                    /*
                     * New job is created on the agent
                     * Driver still alive?
                     *      yes 
                     *          -> Initializing
                     *          Driver uploads all its attachments, or source files
                     *          Driver send the /start signal -> Waiting  
                     *          Server acknowledges by changing state to -> Starting
                     *          Server builds the application
                     *          -> Running
                     *          A timer is started to track the state of the app, and update its state if it
                     *          fails or the driver isn't responsive
                     *          
                     *      no -> Deleting
                     */

                    // Select the first job that is not yet Deleted, i.e. 
                    var group = new Dictionary<Job, JobContext>();

                    while (runId == null && !cancellationToken.IsCancellationRequested)
                    {
                        // Looking for the new group of jobs
                        var next = _jobs.GetAll().FirstOrDefault(x => x.State == JobState.New);

                        if (next != null)
                        {
                            runId = next.RunId;

                            foreach (var job in _jobs.GetAll().Where(x => x.RunId == runId))
                            {
                                group[job] = new JobContext { Job = job };
                            }

                            break;
                        }

                        await Task.Delay(1000);
                    }

                    while (runId != null)
                    {
                        // Update group to include new ones
                        // Iterations add jobs to an active, group. We then need to ignore Deleted jobs (previous iterations)
                        foreach (var job in _jobs.GetAll().Where(x => x.RunId == runId && x.State != JobState.Deleted))
                        {
                            if (!group.ContainsKey(job))
                            {
                                Log.Info($"Adding job '{job.Service}' ({job.Id}) to group");
                                group[job] = new JobContext { Job = job };
                            }
                        }

                        // If the running group is all finished, start the next one
                        if (group.Keys.All(x => x.State == JobState.Deleted))
                        {
                            Log.Info($"All jobs in group are finished");

                            runId = null;
                            break;
                        }

                        foreach (var job in group.Keys)
                        {
                            if (job.State == JobState.Deleted)
                            {
                                continue;
                            }

                            var realCpuCount = Environment.ProcessorCount;
                            if (!string.IsNullOrEmpty(job.CpuSet))
                            {
                                realCpuCount = job.CalculateCpuList().Count;
                            }

                            var context = group[job];

                            Log.Info($"Processing job '{job.Service}' ({job.Id}) in state {job.State}");
                            var startProcessing = DateTime.UtcNow;

                            if (cancellationToken.IsCancellationRequested)
                            {
                                // Agent is trying to stop, delete current jobs
                                Log.Info($"[CRIT] Agent is stopping, deleting job '{job.Service}:{job.Id}'");
                                job.State = JobState.Deleting;
                            }

                            // Restore context for the current job
                            var process = context.Process;

                            var workingDirectory = context.WorkingDirectory;
                            var benchmarksDir = context.BenchmarksDir;
                            var startMonitorTime = context.StartMonitorTime;

                            var tempDir = context.TempDir;
                            var tempDirUsesSourceKey = context.TempDirUsesSourceKey;
                            var sourceDirs = context.SourceDirs;
                            var dockerImage = context.DockerImage;
                            var dockerContainerId = context.DockerContainerId;

                            if (job.State == JobState.New)
                            {
                                var now = DateTime.UtcNow;

                                Log.Info($"Acquiring Job '{job.Service}' ({job.Id})");

                                // Fail fast on invalid dotnet-trace options before doing any
                                // expensive setup (asset restore, clone/build, app launch).
                                // For collect-linux this also verifies the host prerequisites
                                // (Linux, root, kernel >= 6.4) so an unsupported host fails
                                // immediately rather than after the application has started.
                                var (traceOptionsOk, traceOptionsError) = ValidateDotNetTraceOptions(job);
                                if (!traceOptionsOk)
                                {
                                    Log.Error(traceOptionsError);
                                    job.Error = string.IsNullOrEmpty(job.Error) ? traceOptionsError : (job.Error + Environment.NewLine + traceOptionsError);
                                    Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                    job.State = JobState.Failed;
                                    continue;
                                }

                                // Ensure all local assets are available
                                await EnsureDotnetInstallExistsAsync();

                                if (now - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    // The job needs to be deleted
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job '{job.Service}' ({job.Id}).");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }
                                else
                                {
                                    foreach ((var sourceName, var source) in job.Sources)
                                    {
                                        if (!String.IsNullOrEmpty(source.SourceKey))
                                        {
                                            var sourceTempDir = Path.Combine(_rootTempDir, source.SourceKey);
                                            sourceDirs[sourceName] = sourceTempDir;
                                            EnsureSourceFolderExists(sourceTempDir, source);
                                        }
                                    }

                                    if (!String.IsNullOrEmpty(job.BuildKey))
                                    {
                                        tempDir = Path.Combine(_rootTempDir, job.BuildKey);
                                        tempDirUsesSourceKey = true;
                                        EnsureSourceFolderExists(tempDir);
                                    }
                                    else
                                    {
                                        tempDir = GetTempDir();
                                        tempDirUsesSourceKey = false;
                                    }

                                    startMonitorTime = DateTime.UtcNow;
                                    Log.Info($"{job.State} -> Initializing ({job.Service}:{job.Id})");
                                    job.State = JobState.Initializing;
                                }

                                lock (job.Metadata)
                                {
                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksCpu))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksCpu,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "Amount of time the process has utilized the CPU out of 100%",
                                            ShortDescription = "Max Process CPU Usage (%)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksCpuRaw))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksCpuRaw,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "Raw CPU value (not normalized by number of cores)",
                                            ShortDescription = "Max Cores usage (%)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksWorkingSet))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksWorkingSet,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "Amount of working set used by the process (MB)",
                                            ShortDescription = "Max Working Set (MB)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksPrivateMemory))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksPrivateMemory,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "Amount of private memory used by the process (MB)",
                                            ShortDescription = "Max Private Memory (MB)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksBuildTime))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksBuildTime,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "How long it took to build the application (ms)",
                                            ShortDescription = "Build Time (ms)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksStartTime))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksStartTime,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "How long it took to start the application (ms)",
                                            ShortDescription = "Start Time (ms)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksPublishedSize))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksPublishedSize,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "The size of the published application (KB)",
                                            ShortDescription = "Published Size (KB)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksPublishedNativeAOTSizeRaw))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksPublishedNativeAOTSizeRaw,
                                            Aggregate = Operation.All,
                                            Reduce = Operation.All,
                                            Format = "json",
                                            LongDescription = "The size summary of the published native aot application",
                                            ShortDescription = "Native Aot Size summary"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksSymbolsSize))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksSymbolsSize,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Max,
                                            Format = "n0",
                                            LongDescription = "The size of the published symbols (KB)",
                                            ShortDescription = "Symbols Size (KB)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksMemorySwap))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksMemorySwap,
                                            Aggregate = Operation.Delta,
                                            Reduce = Operation.Avg,
                                            Format = "n0",
                                            LongDescription = "Amount of swapped memory (MB)",
                                            ShortDescription = "Swap (MB)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksCpuPeriodsTotal))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksCpuPeriodsTotal,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Sum,
                                            Format = "n0",
                                            LongDescription = "Number of periods that any thread in the cgroup was runnable",
                                            ShortDescription = "Runnable Periods (#)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksCpuPeriodsThrottled))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksCpuPeriodsThrottled,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Sum,
                                            Format = "n0",
                                            LongDescription = "Number of runnable periods in which the application used its entire quota and was throttled",
                                            ShortDescription = "Throttled Periods (#)"
                                        });
                                    }

                                    if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksCpuThrottled))
                                    {
                                        job.Metadata.Enqueue(new MeasurementMetadata
                                        {
                                            Source = "Host Process",
                                            Name = Measurements.BenchmarksCpuThrottled,
                                            Aggregate = Operation.Max,
                                            Reduce = Operation.Sum,
                                            Format = "n0",
                                            LongDescription = "Total amount of time individual threads within the cgroup were throttled",
                                            ShortDescription = "Throttled Time (ns)"
                                        });
                                    }

                                }

                            }
                            else if (job.State == JobState.Failed)
                            {
                                var now = DateTime.UtcNow;

                                // Clean the job in case the driver is not running
                                if (now - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job.");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }
                            }
                            else if (job.State == JobState.Waiting)
                            {
                                // TODO: Race condition if DELETE is called during this code
                                try
                                {
                                    if (OperatingSystem == OperatingSystem.Linux &&
                                        (job.WebHost == WebHost.IISInProcess ||
                                        job.WebHost == WebHost.IISOutOfProcess)
                                        )
                                    {
                                        Log.Info($"Skipping job '{job.Service}' ({job.Id})");
                                        Log.Info($"'{job.WebHost}' is not supported on this platform.");
                                        Log.Info($"{job.State} -> NotSupported");
                                        job.State = JobState.NotSupported;
                                        continue;
                                    }

                                    Log.Info($"Starting job '{job.Service}' ({job.Id})");
                                    Log.Info($"{job.State} -> Starting ({job.Service}:{job.Id})");
                                    job.State = JobState.Starting;

                                    startMonitorTime = DateTime.UtcNow;

                                    workingDirectory = null;
                                    dockerImage = null;

                                    var buildTimeout = job.BuildTimeout > DefaultBuildTimeout
                                        ? job.BuildTimeout
                                        : DefaultBuildTimeout;

                                    var buildStart = DateTime.UtcNow;
                                    var cts = new CancellationTokenSource();
                                    Task buildAndRunTask;

                                    if (job.IsDocker())
                                    {
                                        buildAndRunTask = Task.Run(async () =>
                                        {
                                            (dockerContainerId, dockerImage, workingDirectory) = await DockerBuildAndRun(tempDir, job, dockerHostname, cancellationToken: cts.Token);
                                        });
                                    }
                                    else
                                    {
                                        buildAndRunTask = Task.Run(async () =>
                                        {
                                            benchmarksDir = await CloneRestoreAndBuild(tempDir, job, _dotnethome, context, cts.Token);

                                            if (benchmarksDir == null)
                                            {
                                                // Build error
                                                job.State = JobState.Failed;
                                            }

                                            if (job.State != JobState.Failed && benchmarksDir != null)
                                            {
                                                try
                                                {
                                                    // For buildcache jobs the per-job isolated dotnet home holds the
                                                    // BCS-overlaid runtime; run against it instead of the global home.
                                                    var runtimeDotnetHome = context.BuildCacheDotnetHome ?? _dotnethome;
                                                    process = await StartProcess(hostname, Path.Combine(tempDir, benchmarksDir), job, runtimeDotnetHome, context);

                                                    Log.Info($"Process started: {job.ProcessId}");

                                                    workingDirectory = process.StartInfo.WorkingDirectory;
                                                }
                                                catch (Exception e)
                                                {
                                                    job.Error = "Error while starting the application: " + e.ToString();
                                                    Log.Info(job.Error);

                                                    if (job.State != JobState.Deleting &&
                                                        job.State != JobState.Deleted &&
                                                        job.State != JobState.Failed &&
                                                        job.State != JobState.Stopped
                                                    )
                                                    {
                                                        Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                                        job.State = JobState.Failed;
                                                    }
                                                }
                                            }
                                        });
                                    }

                                    while (job.State != JobState.Failed && !buildAndRunTask.IsCompleted)
                                    {
                                        await Task.Delay(1000);

                                        // Cancel the build if the driver timed out
                                        if (DateTime.UtcNow - job.LastDriverCommunicationUtc > DriverTimeout)
                                        {
                                            Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting build.");

                                            Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                            job.State = JobState.Failed;

                                            cts.Cancel();
                                            await Task.WhenAny(buildAndRunTask, Task.Delay(5000));

                                            if (!buildAndRunTask.IsCompleted)
                                            {
                                                Log.Info($"Build couldn't not be interrupted");
                                            }
                                        }

                                        // Cancel the build if it's taking too long
                                        if (DateTime.UtcNow - buildStart > buildTimeout)
                                        {
                                            Log.Info($"Build is taking too long. Halting build.");
                                            job.Error = "Build is taking too long. Halting build.";

                                            Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                            job.State = JobState.Failed;

                                            cts.Cancel();
                                            await buildAndRunTask;
                                        }

                                        if (buildAndRunTask.IsFaulted)
                                        {
                                            Log.Info($"An unexpected error occurred while building the job. {buildAndRunTask.Exception}");
                                            job.Error = $"An unexpected error occurred while building the job: {buildAndRunTask.Exception.Message}";

                                            Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                            job.State = JobState.Failed;

                                            cts.Cancel();
                                            await buildAndRunTask;
                                        }
                                    }

                                    if (job.State != JobState.Failed)
                                    {
                                        startMonitorTime = DateTime.UtcNow;
                                        var lastMonitorTime = startMonitorTime;
                                        var oldCPUTime = TimeSpan.Zero;

                                        context.Timer = new Timer(_ =>
                                        {

                                            // If we couldn't get the lock it means one of 2 things are true:
                                            // - We're about to dispose so we don't care to run the scan callback anyways.
                                            // - The previous the computation took long enough that the next scan tried to run in parallel
                                            // In either case just do nothing and end the timer callback as soon as possible

                                            if (!Monitor.TryEnter(_synLock))
                                            {
                                                return;
                                            }

                                            // whether to capture a measurement right now, or wait until the delay has passed
                                            var takeMeasurement = context.NextMeasurement < DateTime.UtcNow;

                                            if (takeMeasurement)
                                            {
                                                context.NextMeasurement = context.NextMeasurement + TimeSpan.FromSeconds(job.MeasurementsIntervalSec);
                                            }

                                            try
                                            {
                                                if (context.Disposed || context.Timer == null)
                                                {
                                                    Log.Info($"[Warning!!!] Heartbeat still active while context is disposed ({job.Service}:{job.Id})");
                                                    return;
                                                }

                                                // Pause the timer while we're running
                                                context.Timer.Change(Timeout.Infinite, Timeout.Infinite);

                                                try
                                                {
                                                    var now = DateTime.UtcNow;

                                                    // Stops the job in case the driver is not running
                                                    if (now - job.LastDriverCommunicationUtc > DriverTimeout)
                                                    {
                                                        if (job.State == JobState.Running)
                                                        {
                                                            Log.Info($"[Heartbeat] Driver didn't communicate for {DriverTimeout}. Halting job '{job.Service}' ({job.Id}).");
                                                            Log.Info($"{job.State} -> Stopping ({job.Service}:{job.Id})");
                                                            job.State = JobState.Stopping;
                                                        }
                                                        else
                                                        {
                                                            Log.Info($"Heartbeat is active ({job.Service}:{job.Id}), job is '{job.State}' and driver is AWOL. Job deletion must have failed.");
                                                        }
                                                    }

                                                    if (job.IsDocker())
                                                    {
                                                        // Check the container is still running
                                                        var inspectResult = ProcessUtil.RunAsync("docker", "inspect -f {{.State.Running}} " + dockerContainerId,
                                                                captureOutput: true,
                                                                log: false, throwOnError: false).GetAwaiter().GetResult();


                                                        if (String.Equals(inspectResult.StandardOutput.Trim(), "false"))
                                                        {
                                                            Log.Info($"The Docker container has stopped");
                                                            Log.Info($"{job.State} -> Stopping ({job.Service}:{job.Id})");
                                                            job.State = JobState.Stopping;
                                                        }
                                                        else if (job.State == JobState.Running)
                                                        {
                                                            if (takeMeasurement)
                                                            {
                                                                // Get docker stats
                                                                // docker stats takes two seconds to return the results because it needs to collect data twice (rate is 1/s) to compute CPU usage
                                                                // This makes the rate of measurements 1 every 3s and reduces the number of data points send to the controller
                                                                // Hence dotnet process based jobs are sending 3 times more information

                                                                var result = ProcessUtil.RunAsync("docker", "container stats --no-stream --format \"{{.CPUPerc}}-{{.MemUsage}}\" " + dockerContainerId,
                                                                        log: false, throwOnError: false, captureOutput: true, captureError: true).GetAwaiter().GetResult();

                                                                var stats = result.StandardOutput;

                                                                if (!String.IsNullOrEmpty(stats))
                                                                {
                                                                    // Windows CPU percentages already account for the processor count.
                                                                    RecordDockerStats(job, stats, now, OperatingSystem == OperatingSystem.Linux ? realCpuCount : 1);

                                                                    if (job.CollectSwapMemory && OperatingSystem == OperatingSystem.Linux)
                                                                    {
                                                                        try
                                                                        {
                                                                            job.Measurements.Enqueue(new Measurement
                                                                            {
                                                                                Name = Measurements.BenchmarksMemorySwap,
                                                                                Timestamp = now,
                                                                                Value = GetSwapBytesAsync().GetAwaiter().GetResult() / 1024 / 1024
                                                                            });
                                                                        }
                                                                        catch (Exception e)
                                                                        {
                                                                            Log.Error(e, $"[ERROR] Could not get swap memory:");
                                                                        }
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                    else if (process != null)
                                                    {
                                                        if (process.HasExited)
                                                        {
                                                            job.ExitCode = process.ExitCode;

                                                            if (process.ExitCode != 0)
                                                            {
                                                                Log.Info($"Job failed");

                                                                job.Error = $"Job failed at runtime with exit code {process.ExitCode}:\n{job.Output}";

                                                                if (job.State != JobState.Deleting)
                                                                {
                                                                    Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                                                    job.State = JobState.Failed;
                                                                }
                                                            }
                                                            else
                                                            {
                                                                Log.Info($"Process has exited with exit code {process.ExitCode} ({job.Service}:{job.Id})");

                                                                // Don't revert a Deleting state by mistake
                                                                if (job.State != JobState.Deleting
                                                                    && job.State != JobState.Stopped
                                                                    && job.State != JobState.TraceCollected
                                                                    && job.State != JobState.TraceCollecting
                                                                    && job.State != JobState.Deleted
                                                                    )
                                                                {
                                                                    Log.Info($"{job.State} -> Stopped ({job.Service}:{job.Id})");
                                                                    job.State = JobState.Stopped;
                                                                }
                                                            }
                                                        }
                                                        else if (job.State == JobState.Running)
                                                        {
                                                            // TODO: Accessing the TotalProcessorTime on OSX throws so just leave it as 0 for now
                                                            // We need to dig into this
                                                            Process trackProcess = null;

                                                            if (job.ChildProcessId != 0)
                                                            {
                                                                try
                                                                {
                                                                    trackProcess = Process.GetProcessById(job.ChildProcessId);
                                                                }
                                                                catch
                                                                {
                                                                    // child process is done    
                                                                }
                                                            }
                                                            else
                                                            {
                                                                trackProcess = process;
                                                            }

                                                            if (trackProcess != null)
                                                            {
                                                                try
                                                                {
                                                                    trackProcess.Refresh();
                                                                }
                                                                catch
                                                                {
                                                                    trackProcess = null;
                                                                }
                                                            }

                                                            if (takeMeasurement && trackProcess != null && !trackProcess.HasExited)
                                                            {
                                                                var newCPUTime = OperatingSystem == OperatingSystem.OSX
                                                                    ? TimeSpan.Zero
                                                                    : trackProcess.TotalProcessorTime;

                                                                var elapsed = now.Subtract(lastMonitorTime).TotalMilliseconds;
                                                                var rawCpu = (newCPUTime - oldCPUTime).TotalMilliseconds / elapsed * 100;
                                                                var cpu = Math.Round(rawCpu / realCpuCount);
                                                                lastMonitorTime = now;

                                                                // Ignore first measure
                                                                if (oldCPUTime != TimeSpan.Zero && cpu <= 100)
                                                                {
                                                                    job.Measurements.Enqueue(new Measurement
                                                                    {
                                                                        Name = Measurements.BenchmarksWorkingSet,
                                                                        Timestamp = now,
                                                                        Value = Math.Ceiling((double)trackProcess.WorkingSet64 / 1024 / 1024) // < 1MB still needs to appear as 1MB
                                                                    });

                                                                    job.Measurements.Enqueue(new Measurement
                                                                    {
                                                                        Name = Measurements.BenchmarksPrivateMemory,
                                                                        Timestamp = now,
                                                                        Value = Math.Ceiling((double)trackProcess.PrivateMemorySize64 / 1024 / 1024) // < 1MB still needs to appear as 1MB
                                                                    });

                                                                    job.Measurements.Enqueue(new Measurement
                                                                    {
                                                                        Name = Measurements.BenchmarksCpu,
                                                                        Timestamp = now,
                                                                        Value = cpu
                                                                    });

                                                                    job.Measurements.Enqueue(new Measurement
                                                                    {
                                                                        Name = Measurements.BenchmarksCpuRaw,
                                                                        Timestamp = now,
                                                                        Value = Math.Round(rawCpu)
                                                                    });

                                                                    if (job.CollectSwapMemory && OperatingSystem == OperatingSystem.Linux)
                                                                    {
                                                                        try
                                                                        {
                                                                            job.Measurements.Enqueue(new Measurement
                                                                            {
                                                                                Name = Measurements.BenchmarksMemorySwap,
                                                                                Timestamp = now,
                                                                                Value = GetSwapBytesAsync().GetAwaiter().GetResult() / 1024 / 1024
                                                                            });
                                                                        }
                                                                        catch (Exception e)
                                                                        {
                                                                            Log.Error(e, $"[ERROR] Could not get swap memory:");
                                                                        }
                                                                    }
                                                                }

                                                                oldCPUTime = newCPUTime;
                                                            }
                                                        }
                                                    }
                                                }
                                                catch
                                                {
                                                    Log.Info("An error occurred while tracking a process. Continuing...");
                                                }
                                                finally
                                                {
                                                    // Resume once we finished processing all connections
                                                    context.Timer.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
                                                }
                                            }
                                            finally
                                            {
                                                Monitor.Exit(_synLock);
                                            }
                                        }, null, TimeSpan.FromTicks(0), TimeSpan.FromSeconds(1));
                                    }
                                }
                                catch (Exception e)
                                {
                                    Log.Error(e, $"Error starting job '{job.Service}' ({job.Id})");

                                    if (job.State != JobState.Failed)
                                    {
                                        Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");
                                        job.State = JobState.Failed;
                                    }
                                }
                            }
                            else if (job.State == JobState.Stopping)
                            {
                                Log.Info($"Stopping job '{job.Service}' ({job.Id})");

                                await StopJobAsync();
                            }
                            else if (job.State == JobState.Stopped)
                            {
                                Log.Info($"Job '{job.Service}' ({job.Id}) has stopped, waiting for the driver to delete it");

                                if (DateTime.UtcNow - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    // The job needs to be deleted
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job.");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }
                            }
                            else if (job.State == JobState.Deleting)
                            {
                                Log.Info($"Deleting job '{job.Service}' ({job.Id})");

                                await DeleteJobAsync();
                            }
                            else if (job.State == JobState.TraceCollecting)
                            {
                                // Stop Perfview
                                if (job.Collect || job.Profile && job.ProfileType == Job.PerfViewProfileType)
                                {
                                    if (OperatingSystem == OperatingSystem.Windows)
                                    {
                                        var logFilename = Path.Combine(workingDirectory, "perfview.log");
                                        RunPerfview($"stop /AcceptEula /NoNGenRundown /NoView /LogFile:\"{logFilename}\" {_startPerfviewArguments}", Path.Combine(tempDir, benchmarksDir));
                                    }
                                    else if (OperatingSystem == OperatingSystem.Linux)
                                    {
                                        await StopPerfcollectAsync(job, perfCollectProcess);
                                    }

                                    Log.Info("Trace collected");
                                    Log.Info($"{job.State} -> TraceCollected ({job.Service}:{job.Id})");
                                    job.State = JobState.TraceCollected;
                                }

                                // Stop dotnet-trace
                                if (job.DotNetTrace || job.Profile && job.ProfileType == Job.DotnetTraceProfileType)
                                {
                                    if (dotnetTraceTask != null)
                                    {
                                        if (!dotnetTraceTask.IsCompleted)
                                        {
                                            Log.Info("Stopping dotnet-trace");

                                            dotnetTraceManualReset.Set();

                                            await dotnetTraceTask;

                                            dotnetTraceManualReset = null;
                                            dotnetTraceTask = null;
                                        }


                                        Log.Info("Trace collected");
                                    }
                                    else
                                    {
                                        Log.Info("Trace collection aborted, dotnet-trace was not started");
                                    }

                                    Log.Info($"{job.State} -> TraceCollected ({job.Service}:{job.Id})");
                                    job.State = JobState.TraceCollected;
                                }

                                if (job.Profile && job.ProfileType == Job.UltraProfileType)
                                {
                                    if (profileTask != null)
                                    {
                                        if (!profileTask.IsCompleted)
                                        {
                                            Log.Info($"Waiting for 'Ultra' to stop profiling");

                                            profileManualReset.Set();

                                            await profileTask;

                                            profileManualReset = null;
                                            profileTask = null;
                                        }

                                        Log.Info("Trace collected");
                                    }
                                    else
                                    {
                                        Log.Info("Trace collection aborted, profiler was not started");
                                    }

                                    Log.Info($"{job.State} -> TraceCollected ({job.Service}:{job.Id})");
                                    job.State = JobState.TraceCollected;
                                }

                                // We set the TraceCollected job state after the actual traces when a Dump is collected
                                if (job.DumpProcess && job.State == JobState.TraceCollecting)
                                {
                                    Log.Info($"{job.State} -> TraceCollected ({job.Service}:{job.Id})");
                                    job.State = JobState.TraceCollected;
                                }
                            }
                            else if (job.State == JobState.TraceCollected)
                            {
                                // Ensure the driver is still connected once the trace is collected

                                if (DateTime.UtcNow - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    // The job needs to be deleted
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job.");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }
                            }
                            else if (job.State == JobState.Starting)
                            {
                                var startTimeout = job.StartTimeout > TimeSpan.Zero
                                    ? job.StartTimeout
                                    : StartTimeout
                                    ;

                                if (DateTime.UtcNow - startMonitorTime > startTimeout)
                                {
                                    Log.Info($"Job didn't start during the expected delay");
                                    job.State = JobState.Failed;
                                    job.Error = "Job didn't start during the expected delay. Check that it outputs a startup message on the log.";
                                }

                                if (DateTime.UtcNow - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    // The job needs to be deleted
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job.");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }

                            }
                            else if (job.State == JobState.Initializing)
                            {
                                // Check the driver is still communicating
                                if (DateTime.UtcNow - job.LastDriverCommunicationUtc > DriverTimeout)
                                {
                                    // The job needs to be deleted
                                    Log.Info($"Driver didn't communicate for {DriverTimeout}. Halting job.");
                                    Log.Info($"{job.State} -> Deleting ({job.Service}:{job.Id})");
                                    job.State = JobState.Deleting;
                                }
                            }

                            void StopCounters()
                            {
                                // Releasing Counters

                                Log.Info($"Stopping counters event pipes for job '{job.Service}' ({job.Id})");

                                try
                                {
                                    if (context.CountersTask != null && context.CountersCompletionSource != null)
                                    {
                                        context.CountersCompletionSource.SetResult(true);

                                        Task.WaitAny(new Task[] { context.CountersTask }, 10000);

                                        if (!context.CountersTask.IsCompleted)
                                        {
                                            Log.Error($"[ERROR] Counters could not be stopped in time for job '{job.Service}' ({job.Id})");
                                        }

                                        Log.Info($"Counters stopped for job '{job.Service}' ({job.Id})");
                                    }
                                    else
                                    {
                                        Log.Warning($"[WARNING] No event source open for job '{job.Service}' ({job.Id})");
                                    }
                                }
                                catch (Exception e)
                                {
                                    Log.Error(e, "Error in StopCounters(): ");
                                }
                                finally
                                {
                                    context.CountersTask = null;
                                    context.CountersCompletionSource = null;
                                }
                            }

                            async Task StopJobAsync(bool abortCollection = false)
                            {
                                // Check if we already passed here
                                if (context.Timer == null)
                                {
                                    return;
                                }

                                // Collect dump
                                if (job.DumpProcess)
                                {
                                    Log.Info($"Collecting dump ({job.Service}:{job.Id})");

                                    job.DumpFile = Path.GetTempFileName();

                                    var dumper = new Dumper();
                                    dumper.Collect(job.TrackedProcessId, job.DumpFile, job.DumpType);
                                }

                                Log.Info($"Stopping heartbeat ({job.Service}:{job.Id})");

                                Monitor.Enter(_synLock);

                                try
                                {
                                    context.Timer?.Dispose();
                                    Log.Info($"Heartbeat stopped for ({job.Service}:{job.Id})");
                                }
                                catch (Exception e)
                                {
                                    Log.Error(e, $"[ERROR] Heartbeat failed to stop for ({job.Service}:{job.Id})");
                                }
                                finally
                                {
                                    context.Timer = null;
                                    context.Disposed = true;

                                    Monitor.Exit(_synLock);
                                }

                                // Execute custom script
                                if (!String.IsNullOrEmpty(job.StoppingScript))
                                {
                                    var environmentVariables = new Dictionary<string, string>()
                                    {
                                        ["CRANK_PROCESS_ID"] = job.TrackedProcessId.ToString(),
                                        ["CRANK_WORKING_DIRECTORY"] = workingDirectory
                                    };

                                    var segments = job.StoppingScript.Split(' ', 2);
                                    var processResult = await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", log: true, workingDirectory: workingDirectory, environmentVariables: environmentVariables, cancellationToken: cancellationToken);
                                }

                                // Delete the benchmarks group
                                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && (job.MemoryLimitInBytes > 0 || job.CpuLimitRatio > 0 || !String.IsNullOrEmpty(job.CpuSet)))
                                {
                                    if (CGroupVersion == null)
                                    {
                                        CGroupVersion = await CGroup.GetCGroupVersionAsync();
                                    }

                                    // Read cpu throttling stats

                                    string cpuStats;

                                    if (job.IsDocker())
                                    {
                                        var result = await ProcessUtil.RunAsync("docker", $"exec {dockerContainerId} cat /sys/fs/cgroup/cpu/cpu.stat", throwOnError: false, captureOutput: true);
                                        cpuStats = result.StandardOutput;
                                    }
                                    else
                                    {
                                        cpuStats = await CGroupVersion.GetCpuStatAsync(job);
                                    }

                                    MeasureCpuStats(cpuStats, job);

                                    await CGroupVersion.DeleteAsync(job);
                                }

                                StopCounters();

                                if (process != null && !process.HasExited)
                                {
                                    // Invoking Stop should also abort collection only the job failed.
                                    // The normal workflow is to stop collection using the TraceCollecting state
                                    if (abortCollection)
                                    {
                                        if (job.DotNetTrace || job.Profile && job.ProfileType == Job.PerfViewProfileType)
                                        {
                                            // Abort all PerfView processes
                                            if (OperatingSystem == OperatingSystem.Windows)
                                            {
                                                var logFilename = Path.Combine(workingDirectory, "perfview.log");
                                                RunPerfview($"abort /LogFile:\"{logFilename}\"", Path.GetPathRoot(_perfviewPath));
                                            }
                                            else if (OperatingSystem == OperatingSystem.Linux)
                                            {
                                                await StopPerfcollectAsync(job, perfCollectProcess);
                                            }
                                        }

                                        if (job.DotNetTrace || job.Profile && job.ProfileType == Job.DotnetTraceProfileType)
                                        {
                                            // Stop dotnet-trace if still active
                                            if (dotnetTraceTask != null)
                                            {
                                                if (!dotnetTraceTask.IsCompleted)
                                                {
                                                    Log.Info("Stopping dotnet-trace");

                                                    dotnetTraceManualReset.Set();

                                                    await dotnetTraceTask;

                                                    dotnetTraceManualReset = null;
                                                    dotnetTraceTask = null;
                                                }
                                            }
                                        }

                                        if (job.Profile && job.ProfileType == Job.UltraProfileType)
                                        {
                                            if (!profileTask.IsCompleted)
                                            {
                                                Log.Info($"Waiting for 'Ultra' to stop profiling");

                                                profileManualReset.Set();

                                                await profileTask;

                                                profileManualReset = null;
                                                profileTask = null;
                                            }
                                        }
                                    }

                                    // Stop a child process first if any

                                    foreach (var processId in job.AllProcessIds)
                                    {
                                        Process localProcess;

                                        try
                                        {
                                            localProcess = Process.GetProcessById(processId);
                                        }
                                        catch (ArgumentException)
                                        {
                                            // Happens if the process is not running anymore
                                            continue;
                                        }

                                        if (OperatingSystem == OperatingSystem.Linux)
                                        {
                                            Log.Info($"Invoking SIGTERM ...");

                                            Mono.Unix.Native.Syscall.kill(processId, Mono.Unix.Native.Signum.SIGTERM);

                                            var waitForShutdownDelay = Task.Delay(TimeSpan.FromSeconds(5));

                                            while (!localProcess.HasExited && !waitForShutdownDelay.IsCompletedSuccessfully)
                                            {
                                                await Task.Delay(200);
                                                localProcess.Refresh();
                                            }

                                            if (!localProcess.HasExited)
                                            {
                                                Log.Info($"Invoking SIGINT ...");

                                                Mono.Unix.Native.Syscall.kill(localProcess.Id, Mono.Unix.Native.Signum.SIGINT);

                                                waitForShutdownDelay = Task.Delay(TimeSpan.FromSeconds(5));
                                                while (!localProcess.HasExited && !waitForShutdownDelay.IsCompletedSuccessfully)
                                                {
                                                    await Task.Delay(200);
                                                    localProcess.Refresh();
                                                }
                                            }
                                        }

                                        if (OperatingSystem == OperatingSystem.Windows)
                                        {
                                            if (!localProcess.HasExited)
                                            {
                                                Log.Info("Sending CTRL+C ...");

                                                SendCtrlCSignalToProcess(localProcess);
                                            }
                                        }

                                        if (!localProcess.HasExited)
                                        {
                                            try
                                            {
                                                // Tentatively invoke the shutdown endpoint on the client application
                                                var response = await _benchmarkHttpClient.GetAsync(new Uri(new Uri(job.Url), "/shutdown"));

                                                // Shutdown invoked successfully, wait for the application to stop by itself
                                                if (response.StatusCode == HttpStatusCode.OK)
                                                {
                                                    var epoch = DateTime.UtcNow;

                                                    do
                                                    {
                                                        Log.Info("Shutdown successfully invoked, waiting for graceful shutdown ...");
                                                        await Task.Delay(1000);

                                                    } while (!localProcess.HasExited && (DateTime.UtcNow - epoch < TimeSpan.FromSeconds(5)));
                                                }
                                            }
                                            catch
                                            {
                                                Log.Info($"/shutdown endpoint failed... '{job.Url}/shutdown'");
                                            }
                                        }

                                        if (!localProcess.HasExited)
                                        {
                                            Log.Info($"Forcing process to stop ...");
                                            localProcess.CloseMainWindow();

                                            if (!localProcess.HasExited)
                                            {
                                                localProcess.Kill();
                                            }

                                            localProcess.Dispose();
                                        }
                                        else
                                        {
                                            job.ExitCode = process.ExitCode;
                                        }

                                        Log.Info($"Process has stopped ({job.Service}:{job.Id})");
                                    }


                                    job.State = JobState.Stopped;

                                    process = null;
                                }
                                else if (job.IsDocker())
                                {
                                    await DockerCleanUpAsync(dockerContainerId, dockerImage, job);
                                }
                                else
                                {
                                    job.State = JobState.Stopped;
                                }

                                // Run scripts after the benchmark is stopped
                                if (!String.IsNullOrEmpty(job.AfterScript))
                                {
                                    var environmentVariables = new Dictionary<string, string>()
                                    {
                                        ["CRANK_PROCESS_ID"] = job.TrackedProcessId.ToString(),
                                        ["CRANK_WORKING_DIRECTORY"] = workingDirectory
                                    };

                                    var segments = job.AfterScript.Split(' ', 2);
                                    var processResult = await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", log: true, workingDirectory: workingDirectory, environmentVariables: environmentVariables, runAsRoot: false);

                                    // TODO: Update the output with the result of AfterScript, and change the driver so that it polls the job a last time even when the job is stopped
                                    // if there is an AfterScript
                                }

                                Log.Info($"Process stopped ({job.State} {job.Service}:{job.Id})");
                            }

                            async Task DeleteJobAsync()
                            {
                                try
                                {
                                    await StopJobAsync(abortCollection: true);
                                }
                                finally
                                {
                                    if (_cleanup && !job.NoClean && !tempDirUsesSourceKey && tempDir != null)
                                    {
                                        // Delete traces

                                        TryDeleteFile(job.DumpFile);
                                        TryDeleteFile(job.PerfViewTraceFile);

                                        // Delete application folder
                                        await TryDeleteDirAsync(tempDir);
                                    }

                                    // Build Cache: clean up per-job extracted artifacts and the isolated
                                    // dotnet home so concurrent / future jobs do not see stale state and
                                    // /tmp does not accumulate multi-GB extracts.
                                    if (_cleanup && !job.NoClean)
                                    {
                                        BuildCacheClient.CleanupExtractDir(context.BuildCacheRuntimeExtractDir);
                                        BuildCacheClient.CleanupExtractDir(context.BuildCacheAspNetCoreExtractDir);

                                        // NOTE: context.BuildCacheDotnetHome is a persistent, SHA-keyed,
                                        // LRU-evicted home under BuildCacheClient.HomesRoot — it is shared
                                        // across reused/concurrent jobs on the same bits and MUST NOT be
                                        // deleted here. BuildCacheClient evicts old homes on its own.
                                        context.BuildCacheRuntimeExtractDir = null;
                                        context.BuildCacheAspNetCoreExtractDir = null;
                                        context.BuildCacheDotnetHome = null;
                                    }

                                    // Delete temporary attachment files
                                    // NB: Attachments are already deleted once they are copied, unless the job fails
                                    // to reach that point.

                                    foreach (var attachment in job.Attachments)
                                    {
                                        TryDeleteFile(attachment.TempFilename);
                                    }

                                    tempDir = null;

                                    Log.Info($"{job.State} -> Deleted ({job.Service}:{job.Id})");

                                    job.State = JobState.Deleted;
                                }
                            }

                            // Store context for the current job
                            context.Process = process;

                            context.WorkingDirectory = workingDirectory;
                            context.BenchmarksDir = benchmarksDir;
                            context.StartMonitorTime = startMonitorTime;

                            context.TempDir = tempDir;
                            context.TempDirUsesSourceKey = tempDirUsesSourceKey;
                            context.SourceDirs = sourceDirs;
                            context.DockerImage = dockerImage;
                            context.DockerContainerId = dockerContainerId;

                            var minDelay = TimeSpan.FromSeconds(1);

                            // Wait at least {minDelay} before processing the next job
                            var processTime = DateTime.UtcNow - startProcessing;
                            if (processTime < minDelay)
                            {
                                await Task.Delay(minDelay - processTime);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error(e, $"Unexpected error");
            }
        }

        internal static void RecordDockerStats(Job job, string stats, DateTime timestamp, int cpuCount)
        {
            var data = stats.Trim().Split('-', 2);
            var cpuPercentRaw = data[0].Trim().TrimEnd('%');

            if (double.TryParse(cpuPercentRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var rawCpu)
                && double.IsFinite(rawCpu) && rawCpu >= 0)
            {
                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksCpu,
                    Timestamp = timestamp,
                    Value = Math.Round(rawCpu / cpuCount)
                });

                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksCpuRaw,
                    Timestamp = timestamp,
                    Value = Math.Round(rawCpu)
                });
            }
            else
            {
                Log.Warning($"Could not parse Docker CPU usage '{cpuPercentRaw}' for job '{job.Service}' ({job.Id}).");
            }

            var usedMemoryRaw = data.Length > 1 ? data[1].Split('/')[0].Trim() : "";

            if (TryParseDockerMemory(usedMemoryRaw, out var workingSet))
            {
                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksWorkingSet,
                    Timestamp = timestamp,
                    Value = Math.Ceiling((double)workingSet / 1024 / 1024) // < 1MB still needs to appear as 1MB
                });
            }
            else
            {
                Log.Warning($"Could not parse Docker memory usage '{usedMemoryRaw}' for job '{job.Service}' ({job.Id}).");
            }
        }

        internal static bool TryParseDockerMemory(string value, out long bytes)
        {
            bytes = 0;
            var memory = value.AsSpan().Trim();
            var unitStart = memory.Length;

            while (unitStart > 0 && char.IsLetter(memory[unitStart - 1]))
            {
                unitStart--;
            }

            var factor = memory[unitStart..] switch
            {
                "B" => 1m,
                "KiB" => 1024m,
                "MiB" => 1048576m,
                "GiB" => 1073741824m,
                "TiB" => 1099511627776m,
                "PiB" => 1125899906842624m,
                "EiB" => 1152921504606846976m,
                "kB" or "KB" => 1000m,
                "MB" => 1000000m,
                "GB" => 1000000000m,
                "TB" => 1000000000000m,
                "PB" => 1000000000000000m,
                "EB" => 1000000000000000000m,
                _ => 0m
            };

            if (factor == 0
                || !decimal.TryParse(memory[..unitStart].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                || amount > long.MaxValue / factor)
            {
                return false;
            }

            bytes = (long)(amount * factor);
            return true;
        }

        private static void EnsureSourceFolderExists(string sourceTempDir, Source source = null)
        {
            try
            {
                if (!Directory.Exists(sourceTempDir))
                {
                    Log.Info("Creating source folder: " + sourceTempDir);
                    Directory.CreateDirectory(sourceTempDir);
                }
                else
                {
                    Log.Info("Found source folder: " + sourceTempDir);
                    if (source is not null)
                    {
                        // Force the controller to not send the local folder
                        source.LocalFolder = null;
                    }
                }
            }
            catch
            {
                Log.Warning("[WARNING] Invalid source folder name: " + sourceTempDir);
            }
        }

        private static bool RunPerfview(string arguments, string workingDirectory)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Log.Info($"PerfView is only supported on Windows");
                return false;
            }

            Log.Info($"Starting process '{_perfviewPath} {arguments}' in '{workingDirectory}'");

            var process = new Process()
            {
                StartInfo = {
                    FileName = _perfviewPath,
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                },
                EnableRaisingEvents = true
            };

            process.Start();
            process.WaitForExit();

            var success = process.ExitCode == 0;

            process.Close();
            return success;
        }

        private static Process RunPerfcollect(string arguments, string workingDirectory)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                Log.Info($"PerfCollect is only supported on Linux");
                return null;
            }

            var process = new Process()
            {
                StartInfo = {
                    FileName = "perfcollect",
                    Arguments = arguments,
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                }
            };

            process.OutputDataReceived += (_, e) =>
            {
                if (e != null && e.Data != null)
                {
                    Log.Info(e.Data);
                }
            };

            process.Start();
            process.BeginOutputReadLine();

            Log.Info($"Perfcollect started [{process.Id}]");

            return process;
        }

        private static async Task StopPerfcollectAsync(Job job, Process perfCollectProcess)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                Log.Info($"PerfCollect is only supported on Linux");
                return;
            }

            if (perfCollectProcess == null || perfCollectProcess.HasExited)
            {
                Log.Info($"PerfCollect is not running");
                return;
            }

            var processId = perfCollectProcess.Id;

            Log.Info($"Stopping PerfCollect");

            Mono.Unix.Native.Syscall.kill(processId, Mono.Unix.Native.Signum.SIGINT);

            // Max delay for perfcollect to stop
            var collectTimeout = job.CollectTimeout > TimeSpan.Zero
                ? job.CollectTimeout
                : CollectTimeout
                ;

            var delay = Task.Delay(collectTimeout);

            while (!perfCollectProcess.HasExited && !delay.IsCompletedSuccessfully)
            {
                await Task.Delay(1000);
            }

            if (!perfCollectProcess.HasExited)
            {
                Log.Info($"PerfCollect exceeded allowed time, stopping ...");
                perfCollectProcess.CloseMainWindow();

                if (!perfCollectProcess.HasExited)
                {
                    perfCollectProcess.Kill();
                }

                perfCollectProcess.Dispose();

                do
                {
                    Log.Info($"Waiting for process {processId} to stop ...");

                    await Task.Delay(1000);

                    try
                    {
                        perfCollectProcess = Process.GetProcessById(processId);
                        perfCollectProcess.Refresh();
                    }
                    catch
                    {
                        perfCollectProcess = null;
                    }

                } while (perfCollectProcess != null && !perfCollectProcess.HasExited);
            }

            Log.Info($"PerfCollect process has stopped");

            perfCollectProcess = null;

        }

        private static void ConvertLines(string path)
        {
            Log.Info($"Converting '{path}' ...");

            var content = File.ReadAllText(path);

            if (path.IndexOf("\r\n") >= 0)
            {
                File.WriteAllText(path, path.Replace("\r\n", "\n"));
            }
        }

        private static async Task<(string containerId, string imageName, string workingDirectory)> DockerBuildAndRun(string path, Job job, string hostname, CancellationToken cancellationToken = default(CancellationToken))
        {
            // Docker image names must be lowercase
            var imageName = job.GetNormalizedImageName();

            var reuseFolder = await RetrieveSourcesAsync(job, path);

            if (String.IsNullOrEmpty(job.DockerContextDirectory) && !String.IsNullOrEmpty(job.DockerFile))
            {
                job.DockerContextDirectory = Path.GetDirectoryName(job.DockerFile).Replace("\\", "/");
            }

            var workingDirectory = Path.Combine(path, job.DockerContextDirectory ?? "");

            job.BasePath = workingDirectory;

            // Copy build files before building/publishing
            foreach (var attachment in job.BuildAttachments)
            {
                var filename = Path.Combine(path, attachment.Filename.Replace("\\", "/"));

                Log.Info($"Creating build file: {filename}");

                if (File.Exists(filename))
                {
                    File.Delete(filename);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(filename));

                File.Copy(attachment.TempFilename, filename);
                File.Delete(attachment.TempFilename);
            }
            
            if (!String.IsNullOrEmpty(job.InitScript))
            {
                try
                {
                    var environmentVariables = new Dictionary<string, string>()
                    {
                        ["CRANK_WORKING_DIRECTORY"] = workingDirectory
                    };

                    var segments = job.InitScript.Split(' ', 2);
                    await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", workingDirectory: workingDirectory, log: true, outputDataReceived: job.BuildLog.AddLine, runAsRoot: false);
                }
                catch (Exception ex)
                {
                    Log.Error($"initScript failed: {ex.Message}");
                    throw;
                }
            }
            
            var stopwatch = new Stopwatch();
            stopwatch.Start();

            var imageExists = false;

            if (reuseFolder && job.NoBuild)
            {
                imageExists = await DockerImageExistsAsync(imageName, cancellationToken);

                if (!imageExists)
                {
                    Log.Warning($"Cached build folder found, but Docker image '{imageName}' is missing. Rebuilding image.");
                }
            }

            var requireBuild = !reuseFolder || !job.NoBuild || !imageExists;

            if (!requireBuild)
            {
                Log.Info("Skipping build step, reusing previous build");
            }
            else
            {
                if (!string.IsNullOrEmpty(job.DockerLoad))
                {
                    // The DockerLoad argument contains the path of a tar file that can be loaded

                    Log.Info($"Loading docker image {job.DockerLoad} from {path}");

                    var dockerLoadArguments = $"load -i {job.DockerLoad} ";

                    job.BuildLog.AddLine("docker " + dockerLoadArguments);

                    await ProcessUtil.RunAsync("docker", dockerLoadArguments,
                        workingDirectory: path,
                        cancellationToken: cancellationToken,
                        log: true,
                        outputDataReceived: job.BuildLog.AddLine
                    );
                }
                else
                {
                    var imageToRun = imageName;
                    string buildParameters = "";

                    if (!string.IsNullOrWhiteSpace(job.DockerPull))
                    {
                        imageToRun = job.DockerPull;

                        Log.Info($"Pulling docker image '{job.DockerPull}'");

                        await ProcessUtil.RunAsync("docker", $"image pull {job.DockerPull}",
                            workingDirectory: path,
                            cancellationToken: cancellationToken,
                            log: true,
                            outputDataReceived: job.BuildLog.AddLine
                            );
                    }
                    else
                    {
                        // Apply custom build arguments sent from the driver
                        foreach (var argument in job.BuildArguments)
                        {
                            buildParameters += $"--build-arg {argument} ";
                        }

                        var dockerBuildArguments = $"build --pull {buildParameters} -t {imageName} -f {job.DockerFile} {workingDirectory}";

                        job.BuildLog.AddLine("docker " + dockerBuildArguments);

                        var buildResults = await ProcessUtil.RunAsync("docker", dockerBuildArguments,
                            workingDirectory: path,
                            cancellationToken: cancellationToken,
                            log: true,
                            outputDataReceived: job.BuildLog.AddLine
                            );

                        stopwatch.Stop();

                        job.BuildTime = stopwatch.Elapsed;

                        job.Measurements.Enqueue(new Measurement
                        {
                            Name = Measurements.BenchmarksBuildTime,
                            Timestamp = DateTime.UtcNow,
                            Value = stopwatch.ElapsedMilliseconds
                        });

                        stopwatch.Reset();

                        if (buildResults.ExitCode != 0)
                        {
                            job.Error = job.BuildLog.ToString();
                        }
                    }

                    var dockerInspectArguments = $"inspect -f \"{{{{ .Size }}}}\" {imageToRun}";

                    var inspectResults = await ProcessUtil.RunAsync("docker", dockerInspectArguments,
                        workingDirectory: path,
                        cancellationToken: cancellationToken,
                        captureOutput: true,
                        log: true,
                        outputDataReceived: job.BuildLog.AddLine);

                    if (long.TryParse(inspectResults.StandardOutput.Trim(), out var imageSize))
                    {
                        if (imageSize != 0)
                        {
                            job.PublishedSize = imageSize / 1024;

                            job.Measurements.Enqueue(new Measurement
                            {
                                Name = Measurements.BenchmarksPublishedSize,
                                Timestamp = DateTime.UtcNow,
                                Value = imageSize / 1024
                            });
                        }
                    }
                }
            }

            // Run scripts before the benchmark is run, and after custom build attachments have be uploaded
            if (!String.IsNullOrEmpty(job.BeforeScript))
            {
                var environmentVariables = new Dictionary<string, string>()
                {
                    ["CRANK_WORKING_DIRECTORY"] = workingDirectory
                };

                var segments = job.BeforeScript.Split(' ', 2);
                var processResult = await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", workingDirectory: workingDirectory, log: true, outputDataReceived: job.Output.AddLine, environmentVariables: environmentVariables, runAsRoot: false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return (null, null, null);
            }

            job.EnvironmentVariables.Add("CRANK_AGENT_URL", $"{_localUrl}");
            job.EnvironmentVariables.Add("CRANK_JOB_ID", $"{job.Id}");
            job.EnvironmentVariables.Add("CRANK_JOB_URL", $"{job.Url}");
            job.EnvironmentVariables.Add("CRANK_JOB_LOCAL_URL", $"{_localUrl}/jobs/{job.Id}");

            var environmentArguments = "";

            foreach (var env in job.EnvironmentVariables)
            {
                Log.Info($"Setting ENV: {env.Key} = {env.Value}");
                environmentArguments += $"--env {env.Key}={env.Value} ";
            }

            var containerName = Regex.Replace(imageName, @"[^\w]", "_") + $"-{job.Id}";

            // Stop container in case it failed to stop earlier
            await ProcessUtil.RunAsync("docker", $"stop {containerName}", throwOnError: false);

            // Delete container if the same name already exists.
            // Use -v so any anonymous volumes attached to the leftover container
            // (e.g. the data directory of mysql/postgres images that declare VOLUME)
            // are removed too. Named volumes and bind mounts are preserved.
            await ProcessUtil.RunAsync("docker", $"rm -v {containerName}", throwOnError: false);

            if (!String.IsNullOrWhiteSpace(job.CpuSet))
            {
                environmentArguments += $"--cpuset-cpus=\"{job.CpuSet}\" ";
            }

            if (job.CpuLimitRatio > 0)
            {
                environmentArguments += $"--cpu-quota=\"{Math.Floor(job.CpuLimitRatio * CGroup.DefaultDockerCfsPeriod)}\" ";
            }

            if (job.MemoryLimitInBytes > 0)
            {
                environmentArguments += $"--memory=\"{job.MemoryLimitInBytes}b\" ";
            }

            // docker create --name {containerName}
            var createCommand = $"create {environmentArguments} {job.Arguments} --label benchmarks --name {containerName} --privileged --network host {imageName} {job.DockerCommand}";

            job.BuildLog.AddLine("docker " + createCommand);

            var createCommandResult = await ProcessUtil.RunAsync("docker", $"{createCommand} ",
                throwOnError: true,
                captureOutput: true,
                log: true,
                outputDataReceived: job.BuildLog.AddLine
            );

            // Copy attachments to container.
            foreach (var attachment in job.Attachments)
            {
                var filename = attachment.Filename.Replace("\\", "/");
                var tempFilePath = attachment.TempFilename;

                Log.Info($"Copying output file to container: {filename}");

                string dockerCopyCommand = $"cp {tempFilePath} {containerName}:{filename}";
                var copyResult = await ProcessUtil.RunAsync("docker", $"{dockerCopyCommand} ",
                    throwOnError: true,
                    captureOutput: true,
                    log: true,
                    outputDataReceived: job.BuildLog.AddLine);

                File.Delete(attachment.TempFilename);
            }

            if (job.Collect && job.CollectStartup)
            {
                StartCollection(workingDirectory, job);
            }

            var startCommand = $"start {containerName}";
            job.BuildLog.AddLine("docker " + startCommand);

            var result = await ProcessUtil.RunAsync("docker", $"{startCommand} ",
                throwOnError: true,
                onStart: _ => stopwatch.Start(),
                captureOutput: true,
                log: true,
                outputDataReceived: job.BuildLog.AddLine
            );

            var containerId = result.StandardOutput.Trim();

            job.Url = ComputeServerUrl(hostname, job);

            Log.Info($"Intercepting Docker logs for '{containerId}' ...");

            var process = new Process()
            {
                StartInfo = {
                    FileName = "docker",
                    Arguments = $"logs -f {containerId}",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                },
                EnableRaisingEvents = true
            };

            process.Exited += (_, e) =>
            {
                // Even though the Exited event has been raised, WaitForExit() must still be called to ensure the output buffers
                // have been flushed before the process is considered completely done.
                process.WaitForExit();
            };

            process.Start();

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            if (!String.IsNullOrEmpty(job.ReadyStateText))
            {
                Log.Info($"Waiting for startup signal: '{job.ReadyStateText}'...");

                process.OutputDataReceived += (_, e) =>
                {
                    if (e != null && e.Data != null)
                    {
                        Log.Info(e.Data);

                        job.Output.AddLine(e.Data);

                        if (job.State == JobState.Starting && e.Data.IndexOf(job.ReadyStateText, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Log.Info($"Ready state detected, application is now running...");
                            MarkAsRunning(hostname, job, stopwatch);

                            if (job.Collect && !job.CollectStartup)
                            {
                                StartCollection(workingDirectory, job);
                            }
                        }

                        ParseMeasurementOutput(job, job.Output);
                    }
                };

                // Also listen on the error output
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e != null && e.Data != null)
                    {
                        Log.Info("[STDERR] " + e.Data);

                        job.Output.AddLine("[STDERR] " + e.Data);

                        if (job.State == JobState.Starting && e.Data.IndexOf(job.ReadyStateText, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Log.Info($"Ready state detected, application is now running...");
                            MarkAsRunning(hostname, job, stopwatch);

                            if (job.Collect && !job.CollectStartup)
                            {
                                StartCollection(workingDirectory, job);
                            }
                        }
                    }
                };
            }
            else
            {
                Log.Info($"Trying to contact the application ...");

                process.OutputDataReceived += (_, e) =>
                {
                    if (e != null && e.Data != null)
                    {
                        Log.Info(e.Data);
                        job.Output.AddLine(e.Data);

                        ParseMeasurementOutput(job, job.Output);
                    }
                };

                // Wait until the service is reachable to avoid races where the container started but isn't
                // listening yet. If it keeps failing we ignore it. If the port is unreachable then clients
                // will fail to connect and the job will be cleaned up properly
                if (await WaitToListen(job, hostname, 30))
                {
                    Log.Info($"Application is responding...");
                }
                else
                {
                    Log.Info($"Application MAY be running, continuing...");
                }

                MarkAsRunning(hostname, job, stopwatch);

                if (job.Collect && !job.CollectStartup)
                {
                    StartCollection(workingDirectory, job);
                }
            }

            return (containerId, imageName, workingDirectory);
        }

        private static async Task<bool> DockerImageExistsAsync(string imageName, CancellationToken cancellationToken)
        {
            var result = await ProcessUtil.RunAsync(
                "docker",
                ["image", "inspect", imageName],
                throwOnError: false,
                captureOutput: true,
                captureError: true,
                cancellationToken: cancellationToken);

            return result.ExitCode == 0;
        }

        private static async Task<bool> RetrieveSourcesAsync(Job job, string path)
        {
            if (!string.IsNullOrEmpty(job.BuildKey))
            {
                var optionsDir = Path.Combine(_rootTempDir, "_options");
                if (!Directory.Exists(optionsDir))
                    Directory.CreateDirectory(optionsDir);

                var optionsPath = Path.Combine(optionsDir, $"{job.BuildKey}.json");
                var optionsData = JsonSerializer.Serialize(job.GetBuildKeyData(), JsonOptions);

                if (File.Exists(optionsPath))
                {
                    var cachedOptionsContent = File.ReadAllText(optionsPath);

                    if (!String.Equals(optionsData, cachedOptionsContent))
                    {
                        Log.Info("[INFO] Ignoring existing build folder as it's not matching the request build settings");
                    }
                    else
                    {
                        Log.Info($"Reusing source folder in {path}");
                        return true;
                    }
                }
                else
                {
                    Log.Info($"Creating reuse options.json file");

                    // First time using this folder
                    File.WriteAllText(optionsPath, optionsData);
                }
            }

            foreach (var (sourceName, source) in job.Sources)
            {
                var destinationFolder = Path.Combine(path, source.DestinationFolder ?? sourceName);
                await RetrieveSourceAsync(source, destinationFolder);
            }

            return false;
        }

        private static async Task RetrieveSourceAsync(Source source, string destinationFolder)
        {
            if (!Directory.Exists(destinationFolder))
                Directory.CreateDirectory(destinationFolder);

            string targetDir = destinationFolder;

            if (!String.IsNullOrEmpty(source.SourceKey))
            {
                var sourceFolder = Path.Combine(_rootTempDir, source.SourceKey);

                var optionsDir = Path.Combine(_rootTempDir, "_options");
                if (!Directory.Exists(optionsDir))
                    Directory.CreateDirectory(optionsDir);

                // An options file stores information about what is currently stored inside the folder with the given source key
                var optionsPath = Path.Combine(optionsDir, $"{source.SourceKey}.json");
                var optionsData = JsonSerializer.Serialize(source.GetSourceKeyData(), JsonOptions);

                if (File.Exists(optionsPath))
                {
                    // Verify that the cached options are equal, this prevents multiple users that have set explicit source keys
                    // from reusing each other's sources
                    var cachedOptionsContent = File.ReadAllText(optionsPath);
                    if (!String.Equals(optionsData, cachedOptionsContent))
                    {
                        Log.Info("[INFO] Ignoring existing source folder as it's not matching the request source settings");
                    }
                    else
                    {
                        CopyDirectory(sourceFolder, destinationFolder);
                        return;
                    }
                }
                else
                {
                    // First time using this folder
                    File.WriteAllText(optionsPath, optionsData);
                    targetDir = sourceFolder;
                }
            }

            if (source.SourceCode != null)
            {
                Log.Info($"Extracting source code to {targetDir}");

                ZipFile.ExtractToDirectory(source.SourceCode.TempFilename, targetDir);

                // Convert CRLF to LF on Linux
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    Log.Info($"Converting text files ...");

                    foreach (var file in Directory.GetFiles(targetDir + Path.DirectorySeparatorChar, "*.*", SearchOption.AllDirectories))
                    {
                        ConvertLines(file);
                    }
                }

                File.Delete(source.SourceCode.TempFilename);
            }
            else if (!String.IsNullOrEmpty(source.Repository))
            {
                var branchAndCommit = source.BranchOrCommit.Split('#', 2);

                await Git.CloneAsync(targetDir, source.Repository, shallow: branchAndCommit.Length == 1, branch: branchAndCommit[0], intoCurrentDir: true);

                if (branchAndCommit.Length > 1)
                {
                    await Git.CheckoutAsync(targetDir, branchAndCommit[1]);
                }

                if (source.InitSubmodules)
                {
                    await Git.InitSubModulesAsync(targetDir);
                }
            }

            if (!targetDir.Equals(destinationFolder))
            {
                CopyDirectory(targetDir, destinationFolder);
            }
        }

        // https://learn.microsoft.com/en-us/dotnet/standard/io/how-to-copy-directories
        static void CopyDirectory(string sourceDir, string destinationDir, bool recursive = true)
        {
            if (string.Equals(sourceDir, destinationDir))
                return;

            // Get information about the source directory
            var dir = new DirectoryInfo(sourceDir);

            // Check if the source directory exists
            if (!dir.Exists)
                throw new DirectoryNotFoundException($"Source directory not found: {dir.FullName}");

            // Cache directories before we start copying
            DirectoryInfo[] dirs = dir.GetDirectories();

            // Create the destination directory
            Directory.CreateDirectory(destinationDir);

            // Get the files in the source directory and copy to the destination directory
            foreach (FileInfo file in dir.GetFiles())
            {
                string targetFilePath = Path.Combine(destinationDir, file.Name);
                file.CopyTo(targetFilePath);
            }

            // If recursive and copying subdirectories, recursively call this method
            if (recursive)
            {
                foreach (DirectoryInfo subDir in dirs)
                {
                    string newDestinationDir = Path.Combine(destinationDir, subDir.Name);
                    CopyDirectory(subDir.FullName, newDestinationDir, true);
                }
            }
        }

        private static void ParseMeasurementOutput(Job job, RollingLog standardOutput)
        {

            // Detected custom statistics in stdout, parse it
            if (standardOutput.LastLine.IndexOf("#EndJobStatistics", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Seek the beginning of statistics

                var lines = standardOutput.Get(0);

                var startIndex = lines.Length - 1;

                // Seek backward in case thre are multiple blocks of statistics
                for (; startIndex >= 0; startIndex--)
                {
                    if (lines[startIndex].Contains("#StartJobStatistics", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }

                if (startIndex == lines.Length - 1)
                {
                    Log.Info($"Didn't find start of statistics");
                    return;
                }
                else
                {
                    Log.Info($"Parsing custom measures...");
                }

                var jsonStatistics = String.Join(Environment.NewLine, lines.Skip(startIndex + 1).Take(lines.Length - startIndex - 2));

                try
                {
                    var jobStatistics = JsonSerializer.Deserialize<JobStatistics>(jsonStatistics, JsonOptions);

                    Log.Info($"Found {jobStatistics.Metadata.Count} metadata and {jobStatistics.Measurements.Count} measurements");

                    foreach (var metadata in jobStatistics.Metadata)
                    {
                        job.Metadata.Enqueue(metadata);
                    }

                    foreach (var measurement in jobStatistics.Measurements)
                    {
                        job.Measurements.Enqueue(measurement);
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "[ERROR] Invalid Json payload: ");
                }
            }
        }

        private static async Task<bool> WaitToListen(Job job, string hostname, int maxRetries = 5)
        {
            if (job.IsConsoleApp)
            {
                Log.Info($"Console application detected, not waiting");
                return true;
            }

            Log.Info($"Polling server on {hostname}:{job.Port}");

            for (var i = 1; i <= maxRetries; ++i)
            {
                try
                {
                    using (var tcpClient = new TcpClient())
                    {
                        var connectTask = tcpClient.ConnectAsync(hostname, job.Port);
                        await Task.WhenAny(connectTask, Task.Delay(1000));
                        if (connectTask.IsCompleted)
                        {
                            Log.Info($"Success!");
                            return true;
                        }

                        Log.Info($"Attempt #{i} failed...");
                    }
                }
                catch
                {
                    await Task.Delay(300);
                }
            }

            return false;
        }

        private static async Task DockerCleanUpAsync(string containerId, string imageName, Job job)
        {
            var finalState = JobState.Stopped;

            try
            {
                var state = "";
                await ProcessUtil.RunAsync("docker", "inspect -f {{.State.Running}} " + containerId, throwOnError: false, outputDataReceived: text => state += text + "\n");

                // container is already stopped
                if (state.Contains("false"))
                {
                    var exitCode = "";
                    await ProcessUtil.RunAsync("docker", "inspect -f {{.State.ExitCode}} " + containerId, throwOnError: false, outputDataReceived: text => exitCode += text + "\n");

                    if (exitCode.Trim() != "0")
                    {
                        Log.Info("Job failed");
                        job.Error = job.Output.ToString();
                        finalState = JobState.Failed;
                    }
                }
                else
                {
                    await ProcessUtil.RunAsync("docker", $"stop {containerId}", throwOnError: false);
                }
            }
            finally
            {
                try
                {
                    Log.Info($"Removing container {containerId}");

                    // Use -v so any anonymous volumes attached to this container
                    // (e.g. the data directory of mysql/postgres images that declare VOLUME)
                    // are removed too. Named volumes and bind mounts are preserved, so
                    // scenarios that opt into persistent storage via job.Arguments are unaffected.
                    await ProcessUtil.RunAsync("docker", $"rm --force -v {containerId}", throwOnError: false);

                    if (!String.IsNullOrEmpty(job.BuildKey) && job.NoBuild)
                    {
                        Log.Info($"Keeping image {imageName}");
                    }
                    else if (job.NoClean)
                    {
                        Log.Info($"Removing image {imageName}");

                        // --no-prune: Do not delete untagged parents
                        await ProcessUtil.RunAsync("docker", $"rmi --force --no-prune {imageName}", throwOnError: false);
                    }
                    else
                    {
                        Log.Info($"Removing image {imageName} and its parents");
                        await ProcessUtil.RunAsync("docker", $"rmi --force {imageName}", throwOnError: false);
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "An error occurred while deleting the docker container: " + e.Message);
                    finalState = JobState.Failed;
                }
                finally
                {
                    job.State = finalState;
                }
            }
        }

        /// <summary>
        /// Refreshes BCS state when a previous build folder is reused (the normal build + BCS-resolution
        /// step is skipped via the early return in <see cref="CloneRestoreAndBuild"/>). Reads the reuse
        /// marker written at first build, re-resolves the CURRENT per-repo shas (so "latest" advances on
        /// reuse instead of freezing on the first build's bits), and either re-attaches the still-valid
        /// persistent SHA-keyed dotnet home / re-materializes it on drift (framework-dependent), or
        /// re-overlays the drifted framework into the published output (self-contained). Always re-stamps
        /// the two "+ci.{sha}" reported versions so reused bisection runs stay distinguishable.
        /// No-op unless the job is on the ci channel, BCS is enabled, and a marker exists (an older
        /// agent's reuse folder without a marker degrades gracefully to running the previously-built bits).
        /// </summary>
        private static async Task RefreshBuildCacheForReuseAsync(
            string path, string benchmarkedApp, Job job, string dotnetHome, JobContext jobContext, CancellationToken cancellationToken)
        {
            if (!String.Equals(job.Channel, "ci", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (!_buildCacheEnabled)
            {
                Log.Info("Build Cache: reuse on ci channel but BCS is disabled on this agent; running previously-built bits.");
                return;
            }

            var markerPath = Path.Combine(path, BuildCacheBuildMetaFileName);
            if (!BuildCacheClient.TryReadBuildMeta(markerPath, out var meta) || meta == null)
            {
                Log.Info("Build Cache: no reuse marker found for reused build; running previously-built bits (built by an older agent?).");
                return;
            }

            try
            {
                // Re-resolve current shas for BOTH repos. An empty pin resolves to main's latest, so a
                // reused build advances to newer BCS bits; a pinned sha resolves back to itself (idempotent).
                // The pin is carried by runtimeVersion / aspNetCoreVersion on the ci channel.
                if (!BuildCacheClient.TryResolveCiVersionPin(job.RuntimeVersion, "runtimeVersion", out var runtimeCommitPin, out var runtimePinError))
                {
                    throw new InvalidOperationException(runtimePinError);
                }
                if (!BuildCacheClient.TryResolveCiVersionPin(job.AspNetCoreVersion, "aspNetCoreVersion", out var aspNetCoreCommitPin, out var aspNetCorePinError))
                {
                    throw new InvalidOperationException(aspNetCorePinError);
                }

                var runtimeResolved = await BuildCacheClient.ResolveCommitAsync(
                    _buildCacheBaseUrl, BuildCacheClient.RepoNameRuntime, "main", runtimeCommitPin, null, cancellationToken);

                var aspNetResolved = await BuildCacheClient.ResolveCommitAsync(
                    _buildCacheBaseUrl, BuildCacheClient.RepoNameAspNetCore, "main", aspNetCoreCommitPin, null, cancellationToken);

                var curRuntimeSha = runtimeResolved.commitSha;
                var curAspNetSha = aspNetResolved.commitSha;

                var runtimeDrift = !string.Equals(curRuntimeSha, meta.RuntimeCommitSha, StringComparison.OrdinalIgnoreCase);
                var aspNetDrift = !string.Equals(curAspNetSha, meta.AspNetCoreCommitSha, StringComparison.OrdinalIgnoreCase);

                if (!meta.SelfContained)
                {
                    // Framework-dependent: (re)attach the persistent SHA-keyed dotnet home so StartProcess
                    // runs the intended BCS bits (the per-job temp home is gone after the first job's cleanup).
                    var key = BuildCacheClient.ComputeHomeCacheKey(
                        curRuntimeSha, curAspNetSha, meta.RuntimeVersion, meta.AspNetCoreVersion, meta.Rid);

                    if (BuildCacheClient.TryGetCachedDotnetHome(key, out var cachedHome))
                    {
                        // Exact bits already materialized (this run's shas, possibly by another job) — attach.
                        if (jobContext != null)
                        {
                            jobContext.BuildCacheDotnetHome = cachedHome;
                        }

                        Log.Info($"Build Cache: reuse attached persistent home for runtime {BuildCacheClient.ShortSha(curRuntimeSha)} + aspnetcore {BuildCacheClient.ShortSha(curAspNetSha)} (key '{key}').");
                    }
                    else
                    {
                        // Drift (or LRU eviction of the exact-match home): materialize a new home. Prefer the
                        // first-build home as the base so only the drifted repo's archive is downloaded; fall
                        // back to the global home (download both) if the first-build home was evicted.
                        var firstKey = BuildCacheClient.ComputeHomeCacheKey(
                            meta.RuntimeCommitSha, meta.AspNetCoreCommitSha, meta.RuntimeVersion, meta.AspNetCoreVersion, meta.Rid);
                        var haveFirstHome = BuildCacheClient.TryGetCachedDotnetHome(firstKey, out var firstHome);
                        var baseHome = haveFirstHome ? firstHome : dotnetHome;

                        string runtimeExtract = null;
                        string aspNetExtract = null;

                        // With the first-build home as base, only re-download the side(s) that drifted (the
                        // non-drifted side is cloned from the base home). Without it, rebuild both from scratch.
                        if (!haveFirstHome || runtimeDrift)
                        {
                            runtimeExtract = await BuildCacheClient.DownloadAndExtractAsync(
                                _buildCacheBaseUrl, BuildCacheClient.RepoNameRuntime, curRuntimeSha, runtimeResolved.buildCacheConfig, cancellationToken);
                        }
                        if (!haveFirstHome || aspNetDrift)
                        {
                            aspNetExtract = await BuildCacheClient.DownloadAndExtractAsync(
                                _buildCacheBaseUrl, BuildCacheClient.RepoNameAspNetCore, curAspNetSha, aspNetResolved.buildCacheConfig, cancellationToken);
                        }

                        var bcsHome = BuildCacheClient.EnsureBuildCacheDotnetHome(
                            baseHome,
                            meta.RuntimeVersion,
                            meta.AspNetCoreVersion,
                            runtimeExtract,
                            curRuntimeSha,
                            runtimeResolved.buildCacheConfig,
                            aspNetExtract,
                            curAspNetSha,
                            aspNetResolved.buildCacheConfig,
                            meta.Rid);

                        if (jobContext != null)
                        {
                            jobContext.BuildCacheDotnetHome = bcsHome;
                            jobContext.BuildCacheRuntimeExtractDir = runtimeExtract;
                            jobContext.BuildCacheAspNetCoreExtractDir = aspNetExtract;
                        }

                        Log.Info($"Build Cache: reuse re-materialized persistent home (drift runtime={runtimeDrift}, aspnetcore={aspNetDrift}) key '{key}'.");
                    }
                }
                else if (runtimeDrift || aspNetDrift)
                {
                    // Self-contained: the frameworks are baked into the reused published output. Re-overlay
                    // only the side(s) that drifted so the reused publish reflects the current "latest".
                    var outputFolder = String.IsNullOrEmpty(job.Executable)
                        ? Path.Combine(benchmarkedApp, "published")
                        : benchmarkedApp;

                    var publishProjectFileName = Path.Combine(benchmarkedApp, FormatPathSeparators(job.Project));
                    var assemblyName = GetAssemblyName(job, publishProjectFileName);

                    if (runtimeDrift)
                    {
                        var runtimeExtract = await BuildCacheClient.DownloadAndExtractAsync(
                            _buildCacheBaseUrl, BuildCacheClient.RepoNameRuntime, curRuntimeSha, runtimeResolved.buildCacheConfig, cancellationToken);
                        BuildCacheClient.OverlayPublishedOutput(
                            runtimeExtract, outputFolder, runtimeResolved.buildCacheConfig, assemblyName, BuildCacheClient.BuildCacheFlavor.Runtime);
                        if (jobContext != null)
                        {
                            jobContext.BuildCacheRuntimeExtractDir = runtimeExtract;
                        }
                    }

                    if (aspNetDrift)
                    {
                        var aspNetExtract = await BuildCacheClient.DownloadAndExtractAsync(
                            _buildCacheBaseUrl, BuildCacheClient.RepoNameAspNetCore, curAspNetSha, aspNetResolved.buildCacheConfig, cancellationToken);
                        BuildCacheClient.OverlayPublishedOutput(
                            aspNetExtract, outputFolder, aspNetResolved.buildCacheConfig, assemblyName, BuildCacheClient.BuildCacheFlavor.AspNetCore);
                        if (jobContext != null)
                        {
                            jobContext.BuildCacheAspNetCoreExtractDir = aspNetExtract;
                        }
                    }

                    Log.Info($"Build Cache: reuse re-overlaid self-contained publish (drift runtime={runtimeDrift}, aspnetcore={aspNetDrift}).");
                }

                // Re-stamp the reported versions from the marker's feed versions + the current shas so reused
                // runs are distinguishable and reflect any latest-advance (matches the fresh-build stamping).
                if (!string.IsNullOrEmpty(curRuntimeSha))
                {
                    job.RuntimeVersion = $"{meta.RuntimeVersion}+ci.{BuildCacheClient.ShortSha(curRuntimeSha)}";
                }
                if (!string.IsNullOrEmpty(curAspNetSha))
                {
                    job.AspNetCoreVersion = $"{meta.AspNetCoreVersion}+ci.{BuildCacheClient.ShortSha(curAspNetSha)}";
                }

                // Record the reported versions as result measurements carrying the "+ci.{sha}" stamp. The reuse
                // path returns before the fresh-build measurement recording, so without this a reused ci run would
                // surface no netCoreAppVersion/aspNetCoreVersion at all. Using the existing keys keeps reused and
                // fresh ci runs identical in the results (and in the SQL/ES document). Gated implicitly on the ci
                // channel via the non-empty resolved shas.
                RecordBuildCacheCiVersionMeasurement(
                    job, Measurements.BenchmarksAspNetCoreVersion, "ASP.NET Core Version", meta.AspNetCoreVersion, curAspNetSha);
                RecordBuildCacheCiVersionMeasurement(
                    job, Measurements.BenchmarksNetCoreAppVersion, ".NET Runtime Version", meta.RuntimeVersion, curRuntimeSha);

                // Refresh the marker so a subsequent reuse compares against the shas we just applied.
                if (runtimeDrift || aspNetDrift)
                {
                    try
                    {
                        meta.RuntimeCommitSha = curRuntimeSha;
                        meta.AspNetCoreCommitSha = curAspNetSha;
                        BuildCacheClient.WriteBuildMeta(markerPath, meta);
                    }
                    catch (Exception metaEx)
                    {
                        Log.Info($"Build Cache: could not update reuse marker (non-fatal): {metaEx.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                // Fail loud: a buildcache job that cannot refresh its bits on reuse must not silently run the
                // wrong (feed) runtime.
                job.Error = $"Build Cache: failed to refresh reused build: {ex.Message}";
            }
        }

        /// <summary>
        /// Records a result measurement carrying the "+ci.{sha}" build-cache stamp (feed version + resolved BCS
        /// commit truncated to <see cref="CommitHashLength"/> chars) under the given key. Used by the reuse path,
        /// which returns before the fresh-build version recording, to surface the AspNetCoreVersion/NetCoreAppVersion
        /// measurements for reused ci runs. No-op when the sha is empty or the key was already recorded this job.
        /// </summary>
        private static void RecordBuildCacheCiVersionMeasurement(Job job, string measurementName, string description, string feedVersion, string commitSha)
        {
            if (string.IsNullOrEmpty(commitSha))
            {
                return;
            }

            if (job.Metadata.Any(x => x.Name == measurementName))
            {
                return;
            }

            job.Metadata.Enqueue(new MeasurementMetadata
            {
                Source = "Host Process",
                Name = measurementName,
                Aggregate = Operation.First, // Use first as iterations won't repeat it in next runs
                Reduce = Operation.First,
                Format = "",
                LongDescription = description,
                ShortDescription = description
            });

            // Truncate to 12 chars (CommitHashLength) so the reuse-path value matches the fresh-build
            // AspNetCoreVersion/NetCoreAppVersion (.version-file) measurements, which are also 12-char.
            // (The internal job.RuntimeVersion/AspNetCoreVersion DTO stamp keeps its 8-char ShortSha.)
            var shortSha = commitSha.Length >= CommitHashLength ? commitSha.Substring(0, CommitHashLength) : commitSha;

            job.Measurements.Enqueue(new Measurement
            {
                Name = measurementName,
                Timestamp = DateTime.UtcNow,
                Value = $"{feedVersion}+ci.{shortSha}"
            });
        }

        private static async Task<string> CloneRestoreAndBuild(string path, Job job, string dotnetHome, JobContext jobContext = null, CancellationToken cancellationToken = default)
        {
            var reuseFolder = await RetrieveSourcesAsync(job, path);


            // Computes the location of the benchmarked app
            var benchmarkedApp = path;

            if (!String.IsNullOrEmpty(job.Project))
            {
                benchmarkedApp = Path.Combine(benchmarkedApp, Path.GetDirectoryName(FormatPathSeparators(job.Project)));
            }

            Log.Info($"Benchmarked Application in {benchmarkedApp}");

            // Skip installing dotnet or building project if not necessary
            var requireDotnetBuild =
                !String.IsNullOrEmpty(job.Project) ||
                String.Equals("dotnet", job.Executable, StringComparison.OrdinalIgnoreCase)
            ;

            if (!requireDotnetBuild)
            {
                Log.Info("Skipping build step, not required");
                return path;
            }

            // Skip installing dotnet or building project if already built and build is not requested
            requireDotnetBuild = !reuseFolder || !job.NoBuild;

            if (!requireDotnetBuild)
            {
                Log.Info("Skipping build step, reusing previous build");

                // The reused build folder is being reattached without re-running the build/BCS-resolution
                // step. For the ci channel that means re-resolving current shas and refreshing (or
                // re-attaching) the persistent SHA-keyed dotnet home so a framework-dependent job runs the
                // intended BCS bits (not the feed runtime) and "latest" picks up newer builds on reuse.
                await RefreshBuildCacheForReuseAsync(path, benchmarkedApp, job, dotnetHome, jobContext, cancellationToken);

                return path;
            }

            var env = new Dictionary<string, string>
            {
                // used by recent SDKs
                ["DOTNET_ROOT"] = dotnetHome,
            };

            Log.Info("Downloading build tools");

            // Install latest SDK and runtime
            // * Use custom install dir to avoid changing the default install, which is impossible if other processes
            //   are already using it.
            var buildToolsPath = Path.Combine(path, "buildtools");
            if (!Directory.Exists(buildToolsPath))
            {
                Directory.CreateDirectory(buildToolsPath);
            }

            Log.Info($"Installing dotnet runtimes and sdk");

            // Define which Runtime and SDK will be installed.

            string targetFramework = DefaultTargetFramework;
            string channel = DefaultChannel;

            string runtimeVersion = job.RuntimeVersion;
            string desktopVersion = job.DesktopVersion;
            string aspNetCoreVersion = job.AspNetCoreVersion;
            string sdkVersion = job.SdkVersion;

            ConvertLegacyVersions(ref targetFramework, ref runtimeVersion, ref aspNetCoreVersion);

            var projectFileName = Path.Combine(benchmarkedApp, Path.GetFileName(FormatPathSeparators(job.Project)));

            // If a specific framework is set, use it instead of the detected one
            if (!String.IsNullOrEmpty(job.Framework))
            {
                targetFramework = job.Framework;
                Log.Info($"Specific target framework: '{targetFramework}'");
            }

            // If no version is set for runtime, check project's default tfm
            else if (!IsVersionPrefix(job.RuntimeVersion))
            {
                targetFramework = ResolveProjectTFM(job, projectFileName, targetFramework);
            }

            await PatchProjectFrameworkReferenceAsync(job, projectFileName, targetFramework);

            // If a specific channel is set, use it instead of the detected one
            if (!String.IsNullOrEmpty(job.Channel))
            {
                channel = job.Channel;
            }
            else
            {
                if (targetFramework is "net12.0")
                {
                    channel = "latest";
                }
            }

            // Build Cache Service: on the "ci" channel BOTH the base runtime (Microsoft.NETCore.App, from
            // dotnet/runtime) and the ASP.NET Core shared framework (Microsoft.AspNetCore.App, from
            // dotnet/aspnetcore) are overridden from BCS. Each repo's build is selected via the existing
            // runtimeVersion / aspNetCoreVersion arguments, which on this channel carry a commit SHA (empty
            // = the latest build on the branch) rather than a feed version; a sha pins/bisects that repo
            // while the other stays latest.
            var isBuildCacheChannel = String.Equals(channel, "ci", StringComparison.OrdinalIgnoreCase);
            var useBuildCache = isBuildCacheChannel;

            if (isBuildCacheChannel)
            {
                // On the ci channel runtimeVersion carries a Build Cache commit pin (or empty = latest), not
                // a feed version. The base runtime FOLDER is always the latest feed version (BCS bits overlay
                // on top), so force "latest" here; the pin is parsed from job.RuntimeVersion in the
                // useBuildCache block below. This also keeps a SHA from leaking into ResolveRuntimeVersion.
                runtimeVersion = "latest";
            }
            else if (String.IsNullOrEmpty(runtimeVersion))
            {
                runtimeVersion = channel;
            }

            // For the ci channel, the components NOT overridden by BCS use "latest" from feeds.
            var nonRuntimeChannel = isBuildCacheChannel ? "latest" : channel;

            if (String.IsNullOrEmpty(desktopVersion))
            {
                desktopVersion = nonRuntimeChannel;
            }

            if (isBuildCacheChannel)
            {
                // Same as runtimeVersion: on the ci channel aspNetCoreVersion carries a commit pin, not a
                // feed version. The ASP.NET Core shared-framework FOLDER name is feed-resolved to latest; the
                // CONTENTS are placed directly from the BCS pack. Force "latest"; the pin is parsed below.
                aspNetCoreVersion = "latest";
            }
            else if (String.IsNullOrEmpty(aspNetCoreVersion))
            {
                aspNetCoreVersion = nonRuntimeChannel;
            }

            if (String.IsNullOrEmpty(sdkVersion))
            {
                sdkVersion = nonRuntimeChannel;
            }

            runtimeVersion = await ResolveRuntimeVersion(buildToolsPath, targetFramework, runtimeVersion);

            // Per-repo BCS resolution outputs (both frameworks are always overridden on the ci channel).
            string runtimeBuildCacheCommitSha = null;
            string aspNetCoreBuildCacheCommitSha = null;
            string runtimeBuildCacheExtractDir = null;
            string aspNetCoreBuildCacheExtractDir = null;
            string runtimeBuildCacheConfigResolved = null;
            string aspNetCoreBuildCacheConfigResolved = null;

            // Persistent (SHA-keyed) dotnet-home cache bookkeeping. buildCacheHomeCached lets a
            // framework-dependent build attach an existing home and skip the archive download.
            string buildCacheHomeKey = null;
            string buildCacheHomePath = null;
            string buildCacheRid = null;
            bool buildCacheHomeCached = false;

            if (useBuildCache)
            {
                if (!_buildCacheEnabled)
                {
                    job.Error = "Build Cache channel was requested but Build Cache Service is disabled on this agent (--build-cache-disabled).";
                    return null;
                }

                // On the ci channel runtimeVersion / aspNetCoreVersion carry a Build Cache commit pin (empty
                // = latest build on the branch). Parse them here and fail with a clear message if a version
                // string was supplied instead of a SHA.
                if (!BuildCacheClient.TryResolveCiVersionPin(job.RuntimeVersion, "runtimeVersion", out var runtimeCommitPin, out var runtimePinError))
                {
                    job.Error = runtimePinError;
                    return null;
                }

                if (!BuildCacheClient.TryResolveCiVersionPin(job.AspNetCoreVersion, "aspNetCoreVersion", out var aspNetCoreCommitPin, out var aspNetCorePinError))
                {
                    job.Error = aspNetCorePinError;
                    return null;
                }

                try
                {
                    // Resolve BOTH repos' commits + configs first (cheap JSON lookups). The heavy archive
                    // download is deferred until we know whether a persistent SHA-keyed home already covers
                    // this exact (runtime sha, aspnet sha, versions, rid) combination.
                    // ResolveCommitAsync/DownloadAndExtractAsync derive the flavour (config map + RepoName
                    // path segment) from the repoName we pass, so each repo routes to its own BCS blobs.
                    var runtimeResolved = await BuildCacheClient.ResolveCommitAsync(
                        _buildCacheBaseUrl, BuildCacheClient.RepoNameRuntime, "main", runtimeCommitPin, null, cancellationToken);
                    runtimeBuildCacheCommitSha = runtimeResolved.commitSha;
                    runtimeBuildCacheConfigResolved = runtimeResolved.buildCacheConfig;

                    var aspNetResolved = await BuildCacheClient.ResolveCommitAsync(
                        _buildCacheBaseUrl, BuildCacheClient.RepoNameAspNetCore, "main", aspNetCoreCommitPin, null, cancellationToken);
                    aspNetCoreBuildCacheCommitSha = aspNetResolved.commitSha;
                    aspNetCoreBuildCacheConfigResolved = aspNetResolved.buildCacheConfig;

                    // Resolve REAL feed versions (folder names). The base runtime overlay borrows the feed's
                    // deps.json/runtimeconfig.json; the ASP.NET Core framework folder name must be a real feed
                    // version even though its CONTENTS are placed directly from the BCS pack.
                    runtimeVersion = await ResolveRuntimeVersion(buildToolsPath, targetFramework, "Latest");
                    aspNetCoreVersion = await ResolveAspNetCoreVersion("Latest", targetFramework);

                    // Persistent home cache key is derived from the CONCRETE resolved shas (never "latest"), so
                    // when "latest" advances a reused job re-resolves to a new sha, computes a new key, and picks
                    // up the newer bits instead of freezing on the first build's bits.
                    buildCacheRid = GetPlatformMoniker();
                    buildCacheHomeKey = BuildCacheClient.ComputeHomeCacheKey(
                        runtimeBuildCacheCommitSha, aspNetCoreBuildCacheCommitSha, runtimeVersion, aspNetCoreVersion, buildCacheRid);
                    buildCacheHomeCached = BuildCacheClient.TryGetCachedDotnetHome(buildCacheHomeKey, out buildCacheHomePath);

                    // A framework-dependent build can attach the cached home and skip the archive download
                    // entirely. Self-contained builds must always download because the BCS bits are overlaid
                    // into the freshly-published output (not served from the persistent home).
                    if (!buildCacheHomeCached || job.SelfContained)
                    {
                        runtimeBuildCacheExtractDir = await BuildCacheClient.DownloadAndExtractAsync(
                            _buildCacheBaseUrl, BuildCacheClient.RepoNameRuntime, runtimeBuildCacheCommitSha, runtimeBuildCacheConfigResolved, cancellationToken);
                        aspNetCoreBuildCacheExtractDir = await BuildCacheClient.DownloadAndExtractAsync(
                            _buildCacheBaseUrl, BuildCacheClient.RepoNameAspNetCore, aspNetCoreBuildCacheCommitSha, aspNetCoreBuildCacheConfigResolved, cancellationToken);
                        Log.Info($"Build Cache: runtime {runtimeVersion} (feed) overlaid with BCS {BuildCacheClient.ShortSha(runtimeBuildCacheCommitSha)}; ASP.NET Core {aspNetCoreVersion} placed directly from BCS {BuildCacheClient.ShortSha(aspNetCoreBuildCacheCommitSha)}");
                    }
                    else
                    {
                        Log.Info($"Build Cache: persistent home already covers runtime {BuildCacheClient.ShortSha(runtimeBuildCacheCommitSha)} + aspnetcore {BuildCacheClient.ShortSha(aspNetCoreBuildCacheCommitSha)} (key '{buildCacheHomeKey}'); skipping archive download.");
                    }
                }
                catch (Exception ex)
                {
                    job.Error = $"Build Cache: {ex.Message}";
                    return null;
                }
            }

            sdkVersion = await ResolveSdkVersion(sdkVersion, targetFramework);

            aspNetCoreVersion = await ResolveAspNetCoreVersion(aspNetCoreVersion, targetFramework);

            sdkVersion = PatchOrCreateGlobalJson(job, benchmarkedApp, sdkVersion);

            // Patch NuGet.config to ensure crank sources are included in packageSourceMapping
            PatchNuGetConfig(benchmarkedApp);

            var dotnetInstallStep = "";
            string dotnetFeed = "";

            try
            {
                if (OperatingSystem == OperatingSystem.Windows)
                {
                    desktopVersion = await ResolveDesktopVersion(desktopVersion, targetFramework);

                    if (!_installedSdks.Contains(sdkVersion))
                    {
                        dotnetInstallStep = $"SDK '{sdkVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install latest SDK version (and associated runtime)

                        await ProcessUtil.RetryOnExceptionAsync(3, () =>
                        {
                            if (!TryGetAzureFeedForPackage(PackageTypes.Sdk, sdkVersion, out dotnetFeed))
                            {
                                throw new InvalidOperationException();
                            }

                            return Task.CompletedTask;
                        });

                        var result = await ProcessUtil.RunAsync(_pwsh, $"-NoProfile -ExecutionPolicy unrestricted -Command \"[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Unblock-File -Path .\\dotnet-install.ps1; .\\dotnet-install.ps1 -Version {sdkVersion} -NoPath -SkipNonVersionedFiles -InstallDir {dotnetHome} -AzureFeed {dotnetFeed}\"",
                            log: false,
                            throwOnError: false,
                            workingDirectory: _dotnetInstallPath,
                            environmentVariables: env,
                            cancellationToken: cancellationToken);

                        if (result.ExitCode != 0)
                        {
                            throw new InvalidOperationException();
                        }

                        _installedSdks.Add(sdkVersion);
                    }

                    if (!_installedDotnetRuntimes.Contains(runtimeVersion))
                    {
                        dotnetInstallStep = $"Runtime '{runtimeVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install runtimes required for this scenario

                        if (!TryGetAzureFeedForPackage(PackageTypes.NetCoreApp, runtimeVersion, out dotnetFeed))
                        {
                            throw new InvalidOperationException();
                        }

                        var result = await ProcessUtil.RunAsync(_pwsh, $"-NoProfile -ExecutionPolicy unrestricted -Command \"[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Unblock-File -Path .\\dotnet-install.ps1; .\\dotnet-install.ps1 -Version {runtimeVersion} -Runtime dotnet -NoPath -SkipNonVersionedFiles -InstallDir {dotnetHome} -AzureFeed {dotnetFeed}\"",
                                log: false,
                                throwOnError: false,
                                workingDirectory: _dotnetInstallPath,
                                environmentVariables: env,
                                cancellationToken: cancellationToken);

                        if (result.ExitCode != 0)
                        {
                            throw new InvalidOperationException();
                        }

                        _installedDotnetRuntimes.Add(runtimeVersion);
                    }

                    try
                    {
                        if (!String.IsNullOrEmpty(desktopVersion)
                            && !_installedDesktopRuntimes.Contains(desktopVersion)
                            && !_ignoredDesktopRuntimes.Contains(desktopVersion))
                        {
                            dotnetInstallStep = $"Desktop runtime '{desktopVersion}'";
                            Log.Info($"Installing {dotnetInstallStep} ...");

                            // Don't try to validate the url for Desktop as the logic is not correct.
                            // NB: the release-metadata file contains the direct urls

                            //if (!TryGetAzureFeedForPackage(PackageTypes.WindowsDesktop, desktopVersion, out dotnetFeed))
                            //{
                            //    throw new InvalidOperationException();
                            //}

                            var result = await ProcessUtil.RunAsync(_pwsh, $"-NoProfile -ExecutionPolicy unrestricted -Command \"[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Unblock-File -Path .\\dotnet-install.ps1; .\\dotnet-install.ps1 -Version {desktopVersion} -Runtime windowsdesktop -NoPath -SkipNonVersionedFiles -InstallDir {dotnetHome}\"",
                                    log: false,
                                    throwOnError: false,
                                    workingDirectory: _dotnetInstallPath,
                                    environmentVariables: env,
                                    cancellationToken: cancellationToken);

                            if (result.ExitCode != 0)
                            {
                                throw new InvalidOperationException();
                            }

                            _installedDesktopRuntimes.Add(desktopVersion);
                        }
                        else
                        {
                            desktopVersion = SeekCompatibleDesktopRuntime(dotnetHome, targetFramework, desktopVersion);
                        }
                    }
                    catch
                    {
                        // Record that we don't need to try to download this version next time
                        _ignoredDesktopRuntimes.Add(desktopVersion);

                        // if the specified SDK can't be installed

                        // Seeking already installed Desktop runtimes
                        // c.f. https://github.com/dotnet/sdk/issues/4237

                        desktopVersion = SeekCompatibleDesktopRuntime(dotnetHome, targetFramework, desktopVersion);
                    }

                    if (!_installedAspNetRuntimes.Contains(aspNetCoreVersion))
                    {
                        dotnetInstallStep = $"ASP.NET runtime '{aspNetCoreVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install aspnet runtime required for this scenario

                        if (!TryGetAzureFeedForPackage(PackageTypes.AspNetCore, aspNetCoreVersion, out dotnetFeed))
                        {
                            throw new InvalidOperationException();
                        }

                        var result = await ProcessUtil.RunAsync(_pwsh, $"-NoProfile -ExecutionPolicy unrestricted -Command \"[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Unblock-File -Path .\\dotnet-install.ps1; .\\dotnet-install.ps1 -Version {aspNetCoreVersion} -Runtime aspnetcore -NoPath -SkipNonVersionedFiles -InstallDir {dotnetHome} -AzureFeed {dotnetFeed}\"",
                                log: false,
                                throwOnError: false,
                                workingDirectory: _dotnetInstallPath,
                                environmentVariables: env,
                                cancellationToken: cancellationToken);

                        if (result.ExitCode != 0)
                        {
                            throw new InvalidOperationException();
                        }

                        _installedAspNetRuntimes.Add(aspNetCoreVersion);
                    }
                }
                else
                {
                    if (!_installedSdks.Contains(sdkVersion))
                    {
                        dotnetInstallStep = $"SDK '{sdkVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install latest SDK version (and associated runtime)

                        ProcessResult result = null;

                        await ProcessUtil.RetryOnExceptionAsync(3, async () =>
                        {
                            if (!TryGetAzureFeedForPackage(PackageTypes.Sdk, sdkVersion, out dotnetFeed))
                            {
                                throw new InvalidOperationException();
                            }

                            result = await ProcessUtil.RunAsync("/usr/bin/env", $"bash dotnet-install.sh --version {sdkVersion} --no-path --skip-non-versioned-files --install-dir {dotnetHome} -AzureFeed {dotnetFeed}",
                                    log: false,
                                    throwOnError: false,
                                    workingDirectory: _dotnetInstallPath,
                                    environmentVariables: env,
                                    cancellationToken: cancellationToken);

                            if (result.ExitCode != 0)
                            {
                                throw new InvalidOperationException();
                            }
                        });

                        _installedSdks.Add(sdkVersion);
                    }

                    if (!_installedDotnetRuntimes.Contains(runtimeVersion))
                    {
                        dotnetInstallStep = $"Runtime '{runtimeVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install required runtime

                        if (!TryGetAzureFeedForPackage(PackageTypes.NetCoreApp, runtimeVersion, out dotnetFeed))
                        {
                            throw new InvalidOperationException();
                        }

                        ProcessResult result = await ProcessUtil.RunAsync("/usr/bin/env", $"bash dotnet-install.sh --version {runtimeVersion} --runtime dotnet --no-path --skip-non-versioned-files --install-dir {dotnetHome} -AzureFeed {dotnetFeed}",
                                log: false,
                                throwOnError: false,
                                workingDirectory: _dotnetInstallPath,
                                environmentVariables: env,
                                cancellationToken: cancellationToken);

                        if (result.ExitCode != 0)
                        {
                            throw new InvalidOperationException();
                        }

                        _installedDotnetRuntimes.Add(runtimeVersion);
                    }

                    if (!_installedAspNetRuntimes.Contains(aspNetCoreVersion))
                    {
                        dotnetInstallStep = $"ASP.NET runtime '{aspNetCoreVersion}'";
                        Log.Info($"Installing {dotnetInstallStep} ...");

                        // Install required runtime

                        if (!TryGetAzureFeedForPackage(PackageTypes.AspNetCore, aspNetCoreVersion, out dotnetFeed))
                        {
                            throw new InvalidOperationException();
                        }

                        ProcessResult result = await ProcessUtil.RunAsync("/usr/bin/env", $"bash dotnet-install.sh --version {aspNetCoreVersion} --runtime aspnetcore --no-path --skip-non-versioned-files --install-dir {dotnetHome} -AzureFeed {dotnetFeed}",
                                log: false,
                                throwOnError: false,
                                workingDirectory: _dotnetInstallPath,
                                environmentVariables: env,
                                cancellationToken: cancellationToken);

                        if (result.ExitCode != 0)
                        {
                            throw new InvalidOperationException();
                        }

                        _installedAspNetRuntimes.Add(aspNetCoreVersion);
                    }
                }
            }
            catch
            {
                job.Error = $"dotnet-install could not install a component: {dotnetInstallStep}";

                return null;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var dotnetDir = dotnetHome;

            // Build Cache: build a per-job dotnet home that contains BCS-overlaid runtime + asp.net
            // + host. We DO NOT mutate the global dotnet home — concurrent jobs and subsequent
            // non-buildcache jobs must remain unaffected. The publish step continues to use the
            // global dotnetDir (it has the SDK); only the runtime-resolution paths (metadata
            // reading, crossgen/symbols emit, StartProcess) point at the per-job home.
            var runtimeHomeDir = dotnetDir;

            if (useBuildCache)
            {
                try
                {
                    // EnsureBuildCacheDotnetHome no-ops and returns the existing home on a cache hit
                    // (keyed by the concrete shas + versions + rid), or atomically materializes a new one
                    // on a miss. The home lives under a shared LRU-evicted root, NOT the per-job temp dir,
                    // so it survives job cleanup and is shared across reused/other jobs on the same bits.
                    var bcsHome = BuildCacheClient.EnsureBuildCacheDotnetHome(
                        dotnetDir,
                        runtimeVersion,
                        aspNetCoreVersion,
                        runtimeBuildCacheExtractDir,
                        runtimeBuildCacheCommitSha,
                        runtimeBuildCacheConfigResolved,
                        aspNetCoreBuildCacheExtractDir,
                        aspNetCoreBuildCacheCommitSha,
                        aspNetCoreBuildCacheConfigResolved,
                        buildCacheRid);

                    runtimeHomeDir = bcsHome;

                    // Stash on the JobContext so StartProcess uses this isolated home (FDD). The home is
                    // persistent/LRU-managed, so cleanup must NOT delete it (only the extract dirs).
                    if (jobContext != null)
                    {
                        jobContext.BuildCacheDotnetHome = bcsHome;
                        jobContext.BuildCacheRuntimeExtractDir = runtimeBuildCacheExtractDir;
                        jobContext.BuildCacheAspNetCoreExtractDir = aspNetCoreBuildCacheExtractDir;
                    }

                    // Persist a reuse marker next to the (reusable) build folder capturing the CONCRETE feed
                    // versions + rid + shas resolved here. On a reuseBuild cache hit the build step is skipped
                    // before any BCS resolution runs, so the early-return handler reads this marker to
                    // re-resolve current shas, re-attach/refresh the persistent home, and re-stamp versions.
                    try
                    {
                        BuildCacheClient.WriteBuildMeta(
                            Path.Combine(path, BuildCacheBuildMetaFileName),
                            new BuildCacheClient.BuildCacheBuildMeta
                            {
                                RuntimeVersion = runtimeVersion,
                                AspNetCoreVersion = aspNetCoreVersion,
                                Rid = buildCacheRid,
                                SelfContained = job.SelfContained,
                                RuntimeCommitSha = runtimeBuildCacheCommitSha,
                                AspNetCoreCommitSha = aspNetCoreBuildCacheCommitSha,
                            });
                    }
                    catch (Exception metaEx)
                    {
                        Log.Info($"Build Cache: could not write reuse marker (non-fatal): {metaEx.Message}");
                    }

                    Log.Info($"Build Cache: Isolated dotnet home: {bcsHome}");
                }
                catch (Exception ex)
                {
                    job.Error = $"Build Cache: failed to build isolated dotnet home: {ex.Message}";
                    return null;
                }
            }

            // Updating Job to reflect actual versions used
            job.AspNetCoreVersion = aspNetCoreVersion;
            job.RuntimeVersion = runtimeVersion;
            job.DesktopVersion = desktopVersion;
            job.SdkVersion = sdkVersion;

            if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksNetSdkVersion))
            {
                job.Metadata.Enqueue(new MeasurementMetadata
                {
                    Source = "Host Process",
                    Name = Measurements.BenchmarksNetSdkVersion,
                    Aggregate = Operation.First, // Use first as iterations won't repeat it in next runs
                    Reduce = Operation.First,
                    Format = "",
                    LongDescription = ".NET Core SDK Version",
                    ShortDescription = ".NET Core SDK Version"
                });

                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksNetSdkVersion,
                    Timestamp = DateTime.UtcNow,
                    Value = sdkVersion
                });
            }

            var knownDependencies = new List<Dependency>();

            if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksAspNetCoreVersion))
            {
                try
                {
                    var aspNetCoreVersionFileName = Path.Combine(runtimeHomeDir, "shared", "Microsoft.AspNetCore.App", aspNetCoreVersion, ".version");
                    (_, var aspnetCoreCommitHash) = await ParseLatestVersionFile(aspNetCoreVersionFileName);

                    job.Metadata.Enqueue(new MeasurementMetadata
                    {
                        Source = "Host Process",
                        Name = Measurements.BenchmarksAspNetCoreVersion,
                        Aggregate = Operation.First, // Use first as iterations won't repeat it in next runs
                        Reduce = Operation.First,
                        Format = "",
                        LongDescription = "ASP.NET Core Version",
                        ShortDescription = "ASP.NET Core Version"
                    });

                    job.Measurements.Enqueue(new Measurement
                    {
                        Name = Measurements.BenchmarksAspNetCoreVersion,
                        Timestamp = DateTime.UtcNow,
                        Value = $"{aspNetCoreVersion}+{(useBuildCache ? "ci." : "")}{aspnetCoreCommitHash.Substring(0, CommitHashLength)}"
                    });

                    knownDependencies.Add(new Dependency { Names = new[] { "Microsoft.AspNetCore.App" }, CommitHash = aspnetCoreCommitHash, RepositoryUrl = "https://github.com/dotnet/aspnetcore", Version = aspNetCoreVersion });
                }
                catch (Exception e)
                {
                    Log.Error(e, "[ERROR] Could not record AspNetCoreVersion:");
                }
            }

            if (!job.Metadata.Any(x => x.Name == Measurements.BenchmarksNetCoreAppVersion))
            {
                try
                {
                    var netCoreAppVersionFileName = Path.Combine(runtimeHomeDir, "shared", "Microsoft.NETCore.App", runtimeVersion, ".version");
                    (_, var netCoreAppCommitHash) = await ParseLatestVersionFile(netCoreAppVersionFileName);

                    job.Metadata.Enqueue(new MeasurementMetadata
                    {
                        Source = "Host Process",
                        Name = Measurements.BenchmarksNetCoreAppVersion,
                        Aggregate = Operation.First, // Use first as iterations won't repeat it in next runs
                        Reduce = Operation.First,
                        Format = "",
                        LongDescription = ".NET Runtime Version",
                        ShortDescription = ".NET Runtime Version"
                    });

                    job.Measurements.Enqueue(new Measurement
                    {
                        Name = Measurements.BenchmarksNetCoreAppVersion,
                        Timestamp = DateTime.UtcNow,
                        Value = $"{runtimeVersion}+{(useBuildCache ? "ci." : "")}{netCoreAppCommitHash.Substring(0, CommitHashLength)}"
                    });

                    knownDependencies.Add(new Dependency { Names = new[] { "Microsoft.NETCore.App" }, CommitHash = netCoreAppCommitHash, RepositoryUrl = "https://github.com/dotnet/runtime", Version = runtimeVersion });
                }
                catch (Exception e)
                {
                    Log.Error(e, "[ERROR] Could not record NetCoreAppVersion:");
                }
            }

            // Build and Restore
            var dotnetExecutable = GetDotNetExecutable(dotnetDir);

            var buildParameters =
                $"/p:MicrosoftNETCoreAppPackageVersion={runtimeVersion} " +
                $"/p:MicrosoftAspNetCoreAppPackageVersion={aspNetCoreVersion} " +
                $"/p:GenerateErrorForMissingTargetingPacks=false " +
                $"/p:RestoreNoCache=true " // https://github.com/aspnet/Benchmarks/issues/1445 force no cache for restore to avoid restore failures for packages published within last 30 minutes
                ;

            if (OperatingSystem == OperatingSystem.Windows)
            {
                buildParameters += $"/p:MicrosoftWindowsDesktopAppPackageVersion={desktopVersion} ";
            }

            if (!job.UseRuntimeStore)
            {
                buildParameters += $"/p:MicrosoftNETPlatformLibrary=Microsoft.NETCore.App ";
            }

            // Apply custom build arguments sent from the driver
            foreach (var argument in job.BuildArguments)
            {
                buildParameters += $"{argument} ";
            }

            // Specify tfm in case the project targets multiple one
            buildParameters += $"--framework {targetFramework} ";

            if (job.SelfContained)
            {
                buildParameters += $"--self-contained ";
                buildParameters += $"-r {GetPlatformMoniker()} ";
            }

            // Copy build files before building/publishing
            foreach (var attachment in job.BuildAttachments)
            {
                var filename = Path.Combine(benchmarkedApp, attachment.Filename.Replace("\\", "/"));

                Log.Info($"Creating build file: {filename}");

                if (File.Exists(filename))
                {
                    File.Delete(filename);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(filename));

                File.Copy(attachment.TempFilename, filename);
                File.Delete(attachment.TempFilename);
            }

            // Run init script.
            if (!string.IsNullOrEmpty(job.InitScript))
            {
                try
                {
                    var environmentVariables = new Dictionary<string, string>()
                    {
                        ["CRANK_WORKING_DIRECTORY"] = benchmarkedApp
                    };

                    var segments = job.InitScript.Split(' ', 2);
                    await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", workingDirectory: benchmarkedApp, log: true, outputDataReceived: job.BuildLog.AddLine, runAsRoot: false);
                }
                catch (Exception ex)
                {
                    Log.Error($"initScript failed: {ex.Message}");
                    throw;
                }
            }

            var outputFolder = benchmarkedApp;

            if (String.IsNullOrEmpty(job.Executable))
            {
                outputFolder = Path.Combine(benchmarkedApp, "published");

                var projectName = Path.GetFileName(FormatPathSeparators(job.Project));

                var arguments = $"publish {projectName} -c Release --disable-build-servers -o {outputFolder} {buildParameters}";

                // This might be set already, and the SDK will then use it for some targets files
                // https://github.com/dotnet/sdk/blob/e2faebad758a7d38b5965cda755a17e9e9881599/src/Cli/Microsoft.DotNet.Cli.Utils/MSBuildForwardingAppWithoutLogging.cs#L75
                env["MSBuildSDKsPath"] = Path.Combine(Path.GetDirectoryName(dotnetExecutable), $"sdk/{sdkVersion}/Sdks");
                env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

                // Prevent VBCSCompiler.dll from being started in a different process and incuring random garbage collections during the benchmark
                env["MSBUILDDISABLENODEREUSE"] = "1";

                Log.Info($"Working directory: {benchmarkedApp}");
                Log.Info($"Command line: {dotnetExecutable} {arguments}");

                var stopwatch = new Stopwatch();
                stopwatch.Start();

                job.BuildLog.AddLine($"\nCommand:\ndotnet {arguments}");

                var buildResults = await ProcessUtil.RunAsync(dotnetExecutable, arguments,
                    workingDirectory: benchmarkedApp,
                    environmentVariables: env,
                    throwOnError: false,
                    outputDataReceived: job.BuildLog.AddLine,
                    cancellationToken: cancellationToken
                    );

                if (cancellationToken.IsCancellationRequested)
                {
                    return null;
                }

                job.BuildLog.AddLine($"Exit code: {buildResults.ExitCode}");

                if (buildResults.ExitCode != 0)
                {
                    job.Error = job.BuildLog.ToString();
                    return null;
                }

                stopwatch.Stop();

                job.BuildTime = stopwatch.Elapsed;

                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksBuildTime,
                    Timestamp = DateTime.UtcNow,
                    Value = stopwatch.ElapsedMilliseconds
                });

                Log.Info($"Application published successfully in {job.BuildTime.TotalMilliseconds} ms");

                // Build Cache: overlay BCS binaries onto the just-published app for BOTH frameworks.
                // The per-job dotnet home was built earlier (used for FDD execution + metadata); here
                // we cover the SCD case where the frameworks ship in the publish output. PatchRuntimeConfig
                // still runs with the feed-resolved versions so runtimeconfig.json points to real installed
                // shared-framework dirs.
                if (useBuildCache && (runtimeBuildCacheExtractDir != null || aspNetCoreBuildCacheExtractDir != null))
                {
                    var runtimeShortSha = BuildCacheClient.ShortSha(runtimeBuildCacheCommitSha);
                    var aspNetShortSha = BuildCacheClient.ShortSha(aspNetCoreBuildCacheCommitSha);

                    int publishedOverlay = 0;
                    try
                    {
                        var publishProjectFileName = Path.Combine(benchmarkedApp, FormatPathSeparators(job.Project));
                        var assemblyName = GetAssemblyName(job, publishProjectFileName);

                        if (runtimeBuildCacheExtractDir != null)
                        {
                            publishedOverlay += BuildCacheClient.OverlayPublishedOutput(
                                runtimeBuildCacheExtractDir,
                                outputFolder,
                                runtimeBuildCacheConfigResolved,
                                assemblyName,
                                BuildCacheClient.BuildCacheFlavor.Runtime);
                        }

                        if (aspNetCoreBuildCacheExtractDir != null)
                        {
                            publishedOverlay += BuildCacheClient.OverlayPublishedOutput(
                                aspNetCoreBuildCacheExtractDir,
                                outputFolder,
                                aspNetCoreBuildCacheConfigResolved,
                                assemblyName,
                                BuildCacheClient.BuildCacheFlavor.AspNetCore);
                        }

                        Log.Info($"Build Cache: Overlaid {publishedOverlay} files into published output (runtime {runtimeShortSha}, aspnetcore {aspNetShortSha})");
                    }
                    catch (Exception ex)
                    {
                        job.Error = $"Build Cache: published-output overlay failed: {ex.Message}";
                        return null;
                    }

                    // For self-contained publishes the published output must contain the framework binaries.
                    // For framework-dependent publishes 0 is acceptable here because the per-job dotnet home
                    // already provides BCS bits at runtime.
                    if (job.SelfContained && publishedOverlay == 0)
                    {
                        job.Error = $"Build Cache: published-output overlay copied 0 files for self-contained " +
                                    $"job (runtime {runtimeShortSha}, aspnetcore {aspNetShortSha}). The archive layout may have changed or the platform is not supported.";
                        return null;
                    }
                }

                // Stamp the BCS commit onto each overridden framework's reported version. This runs on the
                // buildcache resolution regardless of whether the archive was downloaded this run (a persistent
                // home cache-hit skips the download but the versions must still carry the resolved sha so
                // bisection runs stay distinguishable). Appended, not replaced, so PatchRuntimeConfig below
                // still uses the clean feed-resolved local versions.
                if (useBuildCache)
                {
                        if (!string.IsNullOrEmpty(runtimeBuildCacheCommitSha))
                        {
                            job.RuntimeVersion = $"{runtimeVersion}+ci.{BuildCacheClient.ShortSha(runtimeBuildCacheCommitSha)}";
                        }
                        if (!string.IsNullOrEmpty(aspNetCoreBuildCacheCommitSha))
                        {
                            job.AspNetCoreVersion = $"{aspNetCoreVersion}+ci.{BuildCacheClient.ShortSha(aspNetCoreBuildCacheCommitSha)}";
                        }
                }

                PatchRuntimeConfig(job, outputFolder, aspNetCoreVersion, runtimeVersion);
            }

            var publishedSize = DirSize(new DirectoryInfo(outputFolder)) / 1024;

            if (publishedSize != 0)
            {
                job.PublishedSize = publishedSize;

                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksPublishedSize,
                    Timestamp = DateTime.UtcNow,
                    Value = publishedSize
                });
            }

            var publishedSizeWithoutSymbols = DirSize(new DirectoryInfo(outputFolder), _ignoredSymbolsExtensions) / 1024;

            if (publishedSize != 0 && publishedSizeWithoutSymbols != 0)
            {
                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksSymbolsSize,
                    Timestamp = DateTime.UtcNow,
                    Value = publishedSize - publishedSizeWithoutSymbols
                });
            }

            Log.Info($"Published size: {job.PublishedSize}");

            var dumperResult = MstatDumper.GetInfo(path);

            if (dumperResult != null)
            {
                job.Measurements.Enqueue(new Measurement
                {
                    Name = Measurements.BenchmarksPublishedNativeAOTSizeRaw,
                    Timestamp = DateTime.UtcNow,
                    Value = dumperResult
                });
            }

            // Copy crossgen in the app folder
            if (job.Collect && OperatingSystem == OperatingSystem.Linux)
            {
                // https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/flat2/microsoft.netcore.app.runtime.linux-x64/index.json
                // This is because the package names were changed.For 3.0 +, look for ~/.nuget/packages/microsoft.netcore.app.runtime.linux-x64/<version>/tools/crossgen.

                Log.Info("Copying crossgen to application folder");

                try
                {
                    // Downloading corresponding package
                    var runtimePath = Path.Combine(_rootTempDir, "RuntimePackages", $"microsoft.netcore.app.runtime.linux-x64.{runtimeVersion}.nupkg");

                    // Ensure the folder already exists
                    Directory.CreateDirectory(Path.GetDirectoryName(runtimePath));

                    if (!File.Exists(runtimePath))
                    {
                        Log.Info($"Downloading runtime package");

                        var found = false;
                        foreach (var feed in _runtimeFeedUrls)
                        {
                            var url = $"{feed}/microsoft.netcore.app.runtime.linux-x64/{runtimeVersion}/microsoft.netcore.app.runtime.linux-x64.{runtimeVersion}.nupkg";

                            if (await DownloadFileAsync(url, runtimePath, maxRetries: 3, timeout: 60, throwOnError: false))
                            {
                                found = true;
                                break;
                            }
                            else
                            {
                                continue;

                            }
                        }

                        if (!found)
                        {
                            throw new Exception("Linux runtime package not found");
                        }
                    }
                    else
                    {
                        Log.Info($"Found runtime package at '{runtimePath}'");
                    }

                    using (var archive = ZipFile.OpenRead(runtimePath))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            if (entry.FullName.EndsWith("/crossgen", StringComparison.OrdinalIgnoreCase))
                            {
                                var crossgenFolder = job.SelfContained
                                    ? outputFolder
                                    : Path.Combine(runtimeHomeDir, "shared", "Microsoft.NETCore.App", runtimeVersion)
                                    ;

                                var crossgenFilename = Path.Combine(crossgenFolder, "crossgen");

                                if (!File.Exists(crossgenFilename))
                                {
                                    // Ensure the target folder is created
                                    Directory.CreateDirectory(Path.GetDirectoryName(crossgenFilename));

                                    entry.ExtractToFile(crossgenFilename);
                                    Log.Info($"Copied crossgen to {crossgenFolder}");
                                }

                                break;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "ERROR: Failed to download crossgen. ");
                }

                Log.Info("Downloading symbols");

                var symbolsFolder = job.SelfContained
                    ? outputFolder
                    : Path.Combine(runtimeHomeDir, "shared", "Microsoft.NETCore.App", runtimeVersion)
                    ;

                // dotnet symbol --symbols --output mySymbols  /usr/share/dotnet/shared/Microsoft.NETCore.App/2.1.0/lib*.so

                await ProcessUtil.RunAsync("/root/.dotnet/tools/dotnet-symbol", $"--symbols -d --output {symbolsFolder} {Path.Combine(symbolsFolder, "lib*.so")}",
                    workingDirectory: benchmarkedApp,
                    throwOnError: false,
                    log: true
                    );
            }

            // Download mono runtime
            if (!string.IsNullOrEmpty(job.UseMonoRuntime) && !string.Equals(job.UseMonoRuntime, "false", StringComparison.OrdinalIgnoreCase))
            {
                if (!job.SelfContained)
                {
                    throw new Exception("The job is trying to use the mono runtime but was not configured as self-contained.");
                }

                await UseMonoRuntimeAsync(runtimeVersion, outputFolder, job.UseMonoRuntime);
            }

            // Copy all output attachments
            foreach (var attachment in job.Attachments)
            {
                var filename = Path.Combine(outputFolder, attachment.Filename.Replace("\\", "/"));

                Log.Info($"Creating output file: {filename}");

                if (File.Exists(filename))
                {
                    File.Delete(filename);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(filename));

                File.Copy(attachment.TempFilename, filename);
                File.Delete(attachment.TempFilename);
            }

            // AOT binaries from output folder using mono
            if (!string.IsNullOrEmpty(job.UseMonoRuntime) && !string.Equals(job.UseMonoRuntime, "false", StringComparison.OrdinalIgnoreCase))
            {
                if (job.UseMonoRuntime.Equals("llvm-aot"))
                {
                    await AOT4Mono(sdkVersion, runtimeVersion, outputFolder);
                }
            }

            if (job.CollectDependencies)
            {
                // This stores the git commit hash for where the project file is located
                string projectGitCommitHash = string.IsNullOrEmpty(job.Project) ?
                    null
                    : await Git.CommitHashAsync(benchmarkedApp, cancellationToken);

                job.Dependencies.Clear();
                job.Dependencies.AddRange(GetDependencies(job, outputFolder, aspNetCoreVersion, runtimeVersion, projectGitCommitHash));
                job.Dependencies.AddRange(knownDependencies);

                CreateDependenciesHash();
            }

            return path;

            void CreateDependenciesHash()
            {
                foreach (var dependency in job.Dependencies)
                {
                    var names = String.Concat(dependency.Names);
                    var bytes = XxHash64.Hash(Encoding.UTF8.GetBytes(names));
                    dependency.Id = Convert.ToBase64String(bytes);
                }
            }

            long DirSize(DirectoryInfo d, params string[] ignoredExtensions)
            {
                long size = 0;
                // Add file sizes.
                var fis = d.GetFiles();
                foreach (var fi in fis)
                {
                    if (ignoredExtensions != null && ignoredExtensions.Contains(fi.Extension, StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    size += fi.Length;
                }
                // Add subdirectory sizes.
                var dis = d.GetDirectories();
                foreach (var di in dis)
                {
                    size += DirSize(di);
                }
                return size;
            }
        }

        /// <summary>
        /// Returns the platform moniker used by .NET (win-x64, linux-x64, osx-x64, linux-arm64, osx-arm64, win-arm64).
        /// </summary>
        private static string GetPlatformMoniker()
        {
            // Delegate to the single shared RID resolver so the publish RID and the BCS archive/config
            // selection (BuildCacheClient.ResolveBuildCacheConfig) can never diverge. BuildCacheClient's
            // resolver is behavior-identical to the historical body here (win non-arm64 -> win-x64,
            // including x86; osx/linux arm64 vs x64).
            return BuildCacheClient.GetPlatformMoniker();
        }

        private static string GetAssemblyName(Job job, string projectFileName)
        {
            if (File.Exists(projectFileName))
            {
                var project = XDocument.Load(projectFileName);
                var assemblyNameElement = project.Root
                    .Elements("PropertyGroup")
                    .Select(x => x.Element("AssemblyName"))
                    .FirstOrDefault();

                if (assemblyNameElement != null)
                {
                    Log.Info($"Detected custom assembly name: '{assemblyNameElement.Value}'");
                    return assemblyNameElement.Value;
                }
            }

            return Path.GetFileNameWithoutExtension(FormatPathSeparators(job.Project));
        }
        private static string ResolveProjectTFM(Job job, string projectFileName, string targetFramework)
        {
            if (File.Exists(projectFileName))
            {
                var project = XDocument.Load(projectFileName);
                var targetFrameworkElement = project.Root
                    .Elements("PropertyGroup")
                    .Where(p => !p.Attributes("Condition").Any())
                    .SelectMany(x => x.Elements("TargetFramework"))
                    .FirstOrDefault();

                if (targetFrameworkElement != null)
                {
                    targetFramework = targetFrameworkElement.Value;

                    Log.Info($"Detected target framework: '{targetFramework}'");
                }
                else
                {
                    var targetFrameworksElement = project.Root
                        .Elements("PropertyGroup")
                        .Where(p => !p.Attributes("Condition").Any())
                        .SelectMany(x => x.Elements("TargetFrameworks"))
                        .FirstOrDefault();

                    if (targetFrameworksElement != null)
                    {
                        targetFramework = targetFrameworksElement.Value.Split(';').FirstOrDefault();

                        Log.Info($"Detected target framework: '{targetFramework}'");
                    }
                }
            }
            else
            {
                Log.Info($"Project file not found: '{projectFileName}'");
            }

            return targetFramework;
        }

        private static bool IsVersionPrefix(string version)
        {
            return !String.IsNullOrEmpty(version) && char.IsDigit(version[0]);
        }

        /// <summary>
        /// Alters the csproj to force the TFM and the framework versions defined in the job. 
        /// </summary>
        private static async Task PatchProjectFrameworkReferenceAsync(Job job, string projectFileName, string targetFramework, HashSet<string> processed = null)
        {
            // Normalize the project filename
            projectFileName = Path.GetFullPath(projectFileName);

            // If the project is already being processed, return
            if (processed != null && !processed.Add(projectFileName))
            {
                return;
            }

            if (File.Exists(projectFileName))
            {
                Log.Info($"Patching project file '{projectFileName}'");

                await ProcessUtil.RetryOnExceptionAsync(3, async () =>
                {
                    XDocument project;

                    using (var projectFileStream = File.OpenRead(projectFileName))
                    {
                        project = await XDocument.LoadAsync(projectFileStream, LoadOptions.None, new CancellationTokenSource(3000).Token);
                    }

                    if (job.PatchReferences)
                    {
                        if (processed == null)
                        {
                            processed = new HashSet<string>() { projectFileName };
                        }

                        // Search all project references (depth-first)

                        var relativeProjectReferences = project.Root.Elements("ItemGroup").Elements("ProjectReference").Select(x => x.Attribute("Include").Value).Where(x => !string.IsNullOrEmpty(x));

                        foreach (var relativeProjectReference in relativeProjectReferences)
                        {
                            var projectReference = Path.Combine(Path.GetDirectoryName(projectFileName), relativeProjectReference);

                            await PatchProjectFrameworkReferenceAsync(job, projectReference, targetFramework, processed);
                        }
                    }

                    // Remove existing <TargetFramework(s)> element

                    var targetFrameworksElements = project.Root.Elements("PropertyGroup").Elements("TargetFrameworks");

                    if (targetFrameworksElements.Any())
                    {
                        var targetFrameworksElement = targetFrameworksElements.First();
                        targetFrameworksElement.Value = targetFramework;

                        // Replace <TargetFrameworks> by <TargetFramework> to circumvent https://github.com/dotnet/sdk/issues/32536
                        targetFrameworksElement.Name = "TargetFramework";
                    }
                    else
                    {
                        var targetFrameworkElements = project.Root.Elements("PropertyGroup").Elements("TargetFramework");

                        if (targetFrameworkElements.Any())
                        {
                            var targetFrameworkElement = targetFrameworkElements.First();
                            targetFrameworkElement.Value = targetFramework;
                        }
                    }

                    // Add FrameworkReference tags

                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                    {
                        project.Root.Add(
                            new XElement("ItemGroup",
                                new XElement("FrameworkReference",
                                    new XAttribute("Update", "Microsoft.AspNetCore.App"),
                                    new XAttribute("RuntimeFrameworkVersion", "$(MicrosoftAspNetCoreAppPackageVersion)")
                                    ),
                                new XElement("FrameworkReference",
                                    new XAttribute("Update", "Microsoft.NETCore.App"),
                                    new XAttribute("RuntimeFrameworkVersion", "$(MicrosoftNETCoreAppPackageVersion)")
                                )
                            )
                        );
                    }
                    else
                    {
                        project.Root.Add(
                            new XElement("ItemGroup",
                                new XElement("FrameworkReference",
                                    new XAttribute("Update", "Microsoft.AspNetCore.App"),
                                    new XAttribute("RuntimeFrameworkVersion", "$(MicrosoftAspNetCoreAppPackageVersion)")
                                    ),
                                new XElement("FrameworkReference",
                                    new XAttribute("Update", "Microsoft.NETCore.App"),
                                    new XAttribute("RuntimeFrameworkVersion", "$(MicrosoftNETCoreAppPackageVersion)")
                                    ),
                                new XElement("FrameworkReference",
                                    new XAttribute("Update", "Microsoft.WindowsDesktop.App"),
                                    new XAttribute("RuntimeFrameworkVersion", "$(MicrosoftWindowsDesktopAppPackageVersion)")
                                    )
                            )
                        );
                    }

                    // Pin Extensions packages to the ones of the same runtime version
                    var extensionsItemGroup = new XElement("ItemGroup");
                    project.Root.Add(extensionsItemGroup);

                    foreach (var packageEntry in job.PackageReferences)
                    {
                        extensionsItemGroup.Add(
                            new XElement("PackageReference",
                                new XAttribute("Include", packageEntry.Key),
                                new XAttribute("Version", packageEntry.Value)
                            )
                        );
                    }

                    // Exclude "published" folder from content to prevent recursively copying it after each cached build
                    project.Root.Add(
                        new XElement("ItemGroup",
                            new XElement("Content",
                                new XAttribute("Update", "published\\**"),
                                new XAttribute("CopyToPublishDirectory", "Never")
                            )
                        )
                    );

                    using (var projectFileStream = File.CreateText(projectFileName))
                    {
                        await project.SaveAsync(projectFileStream, SaveOptions.None, new CancellationTokenSource(3000).Token);
                    }
                });
            }
        }

        private static void ConvertLegacyVersions(ref string targetFramework, ref string runtimeVersion, ref string aspNetCoreVersion)
        {
            // Converting legacy values

            if (runtimeVersion.EndsWith("*")) // 6.0.*
            {
                targetFramework = "net" + ExtractVersionPrefix(runtimeVersion);
                runtimeVersion = "edge";
            }
            else if (runtimeVersion.Split('.').Length == 2) // 6.0
            {
                targetFramework = "net" + ExtractVersionPrefix(runtimeVersion);
                runtimeVersion = "current";
            }

            if (aspNetCoreVersion.EndsWith("*")) // 6.*
            {
                aspNetCoreVersion = "edge";
            }
            else if (aspNetCoreVersion.Split('.').Length == 2) // 6.0
            {
                aspNetCoreVersion = "current";
            }
        }

        private static string SeekCompatibleDesktopRuntime(string dotnetHome, string targetFramework, string desktopVersion)
        {
            var versionPrefix = ExtractVersionPrefix(targetFramework);

            foreach (var dir in Directory.GetDirectories(Path.Combine(dotnetHome, "shared", "Microsoft.WindowsDesktop.App")))
            {
                var version = new DirectoryInfo(dir).Name;
                _installedDesktopRuntimes.Add(version);

                // At least one matching Desktop runtime should be found as the sdk was installed before
                if (version.StartsWith(versionPrefix))
                {
                    desktopVersion = version;
                }
            }

            return desktopVersion;
        }

        private static async Task<string> ResolveAspNetCoreVersion(string aspNetCoreVersion, string targetFramework)
        {
            (_, _, var currentAspNetCoreVersion, _) = await GetCurrentVersions(targetFramework);
            var versionPrefix = ExtractVersionPrefix(targetFramework);

            // Define which ASP.NET Core packages version to use

            switch (aspNetCoreVersion.ToLowerInvariant())
            {
                case "ci":
                    // Defensive: on the ci channel aspNetCoreVersion is forced to "latest" before this point
                    // (the BCS pack is placed into the feed-resolved folder), so this normally isn't hit.
                    // Treat the raw sentinel as Latest so the shared-framework version still resolves to a
                    // real feed version (the folder the BCS bits are placed into).
                    aspNetCoreVersion = await ResolveAspNetCoreVersion("Latest", targetFramework);
                    Log.Info($"ASP.NET: {aspNetCoreVersion} (ci → Latest)");
                    break;
                case "current":
                    aspNetCoreVersion = string.IsNullOrEmpty(currentAspNetCoreVersion)
                        ? await ResolveAspNetCoreVersion("Latest", targetFramework)
                        : currentAspNetCoreVersion;

                    Log.Info($"ASP.NET: {aspNetCoreVersion} (Current)");
                    break;
                case "latest":
                    // Pin the coherent RTM build until GA artifacts are available under their stable versions.
                    if (versionPrefix == "11.0")
                    {
                        aspNetCoreVersion = "11.0.0-rtm.26480.113";
                        Log.Info($"ASP.NET: {aspNetCoreVersion} (Hard-coded until GA)");
                        break;
                    }

                    // aspnet runtime service releases are not published on feeds
                    if (!_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out var supportedVersion))
                    {
                        aspNetCoreVersion = currentAspNetCoreVersion;
                        Log.Info($"ASP.NET: {aspNetCoreVersion} (Latest - Fallback on Current)");
                    }
                    else
                    {
                        switch (supportedVersion.LatestVersionSource)
                        {
                            case LatestVersionSource.ProductCommit:
                                var productsInfo = await GetLatestProductVersions(supportedVersion);
                                aspNetCoreVersion = productsInfo["aspnetcore"]["version"].ToString();
                                Log.Info($"ASP.NET: {aspNetCoreVersion} (Latest - Coherent version in {versionPrefix} SDK)");
                                break;
                            case LatestVersionSource.FlatContainer:
                                aspNetCoreVersion = await GetFlatContainerVersion(GetFlatContainerUrl(supportedVersion, PackageTypes.AspNetCore), versionPrefix, checkDotnetInstallUrl: true);
                                Log.Info($"ASP.NET: {aspNetCoreVersion} (Latest - From {versionPrefix} feed)");
                                break;
                            default:
                                aspNetCoreVersion = currentAspNetCoreVersion;
                                Log.Info($"ASP.NET: {aspNetCoreVersion} (Latest - Fallback on Current)");
                                break;
                        }
                    }
                    break;
                case "edge":
                    // aspnet runtime service releases are not published on feeds
                    if (_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out supportedVersion))
                    {
                        aspNetCoreVersion = await GetFlatContainerVersion(GetFlatContainerUrl(supportedVersion, PackageTypes.AspNetCore), versionPrefix, checkDotnetInstallUrl: true);
                        Log.Info($"ASP.NET: {aspNetCoreVersion} (Edge - From {versionPrefix} feed)");
                    }
                    else
                    {
                        aspNetCoreVersion = currentAspNetCoreVersion;
                        Log.Info($"ASP.NET: {aspNetCoreVersion} (Edge - Fallback on Current)");
                    }
                    break;
                default:
                    Log.Info($"ASP.NET: {aspNetCoreVersion} (Specific)");
                    break;
            }

            return aspNetCoreVersion;
        }

        private static string PatchOrCreateGlobalJson(Job job, string benchmarkedApp, string sdkVersion)
        {
            // Looking for the first existing global.json file to update

            var globalJsonPath = new DirectoryInfo(benchmarkedApp);

            while (globalJsonPath != null && !File.Exists(Path.Combine(globalJsonPath.FullName, "global.json")) && globalJsonPath != null)
            {
                globalJsonPath = globalJsonPath.Parent;
            }

            globalJsonPath = globalJsonPath ?? new DirectoryInfo(benchmarkedApp);

            var globalJsonFilename = Path.Combine(globalJsonPath.FullName, "global.json");

            if (job.NoGlobalJson)
            {
                if (!File.Exists(globalJsonFilename))
                {
                    Log.Info($"Could not find global.json file");
                }
                else
                {
                    Log.Info($"Searching SDK version in global.json");

                    var globalObject = JsonNode.Parse(File.ReadAllText(globalJsonFilename), documentOptions: JsonParseOptions).AsObject();
                    sdkVersion = globalObject["sdk"]["version"].ToString();

                    // Patch global.json such that the version for SDK is preserved even though a new one is locally available
                    globalObject["sdk"]["allowPrerelease"] = true;
                    globalObject["sdk"]["rollForward"] = "disable";

                    File.WriteAllText(globalJsonFilename, globalObject.ToJsonString(IndentedJsonOptions));

                    Log.Info($"Detecting global.json SDK version: {sdkVersion}");
                }
            }
            else
            {
                if (!File.Exists(globalJsonFilename))
                {
                    // No global.json found
                    Log.Info($"Creating custom global.json");

                    var globalJson = "{ \"sdk\": { \"version\": \"" + sdkVersion + "\" } }";
                    File.WriteAllText(Path.Combine(benchmarkedApp, "global.json"), globalJson);
                }
                else
                {
                    // File found, we need to update it
                    Log.Info($"Patching existing global.json file");

                    var globalObject = JsonNode.Parse(File.ReadAllText(globalJsonFilename), documentOptions: JsonParseOptions).AsObject();

                    // Create the "sdk" property if it doesn't exist
                    globalObject.TryAdd("sdk", new JsonObject());

                    // "sdk": {
                    //    "version": "6.0.101",
                    //    "allowPrerelease": true,
                    //    "rollForward": "disable"
                    // }

                    globalObject["sdk"]["version"] = JsonValue.Create(sdkVersion);
                    globalObject["sdk"]["allowPrerelease"] = true;
                    globalObject["sdk"]["rollForward"] = "disable";

                    File.WriteAllText(globalJsonFilename, globalObject.ToJsonString(IndentedJsonOptions));
                }
            }

            return sdkVersion;
        }

        private static string GetFeedName(SupportedDotNetVersion version)
        {
            return $"dotnet{version.Version[..version.Version.IndexOf('.')]}";
        }

        private static string GetNuGetFeedUrl(string feedName)
        {
            return $"{DncengPublicPackagingUrl}/{feedName}/nuget/v3/index.json";
        }

        private static string GetNuGetFlatContainerUrl(string feedName)
        {
            return $"{DncengPublicPackagingUrl}/{feedName}/nuget/v3/flat2";
        }

        private static string GetFlatContainerUrl(SupportedDotNetVersion version, PackageTypes packageType)
        {
            var packageName = packageType switch
            {
                PackageTypes.AspNetCore => "Microsoft.AspNetCore.App.Runtime.linux-x64",
                PackageTypes.NetCoreApp => "Microsoft.NetCore.App.Runtime.linux-x64",
                _ => throw new ArgumentOutOfRangeException(nameof(packageType))
            };

            return $"{GetNuGetFlatContainerUrl(GetFeedName(version))}/{packageName}/index.json";
        }

        private static async Task<JsonObject> GetLatestProductVersions(SupportedDotNetVersion version)
        {
            var url = $"https://aka.ms/dotnet/{version.Version}.1xx/daily/productCommit-{GetPlatformMoniker()}.json";
            return JsonNode.Parse(await DownloadContentAsync(url, cacheDuration: _latestProductVersionsCacheDuration), documentOptions: JsonParseOptions).AsObject();
        }

        private static Dictionary<string, string> CreateCrankNuGetSources()
        {
            var sources = new Dictionary<string, string>();

            foreach (var version in _supportedDotNetVersions)
            {
                var feedName = GetFeedName(version);
                sources[feedName] = GetNuGetFeedUrl(feedName);
                sources[$"{feedName}-transport"] = GetNuGetFeedUrl($"{feedName}-transport");
            }

            sources[DotnetPublicFeedName] = GetNuGetFeedUrl(DotnetPublicFeedName);
            return sources;
        }

        private static XDocument CreateNuGetConfig(bool includeCrankSources = false)
        {
            var packageSources = new XElement("packageSources", new XElement("clear"));

            if (includeCrankSources)
            {
                packageSources.Add(_crankNuGetSources.Select(source =>
                    new XElement("add",
                        new XAttribute("key", source.Key),
                        new XAttribute("value", source.Value))));
            }

            return new XDocument(new XElement("configuration", packageSources));
        }

        // NuGet sources that crank injects for package restore (key -> URL)
        private static readonly Dictionary<string, string> _crankNuGetSources = CreateCrankNuGetSources();

        /// <summary>
        /// Patches or creates NuGet.config to ensure required package sources are available.
        /// Also adds packageSourceMapping entries when that section exists to ensure sources aren't ignored.
        /// </summary>
        internal static void PatchNuGetConfig(string benchmarkedApp)
        {
            // Look for the nearest NuGet.config file up the directory tree
            var currentDir = new DirectoryInfo(benchmarkedApp);
            FileInfo nugetConfigFile = null;

            while (currentDir != null && nugetConfigFile == null)
            {
                // NuGet.config can have various casings
                nugetConfigFile = currentDir.GetFiles("nuget.config", SearchOption.TopDirectoryOnly)
                    .Concat(currentDir.GetFiles("NuGet.config", SearchOption.TopDirectoryOnly))
                    .Concat(currentDir.GetFiles("NuGet.Config", SearchOption.TopDirectoryOnly))
                    .FirstOrDefault();

                if (nugetConfigFile == null)
                {
                    currentDir = currentDir.Parent;
                }
            }

            XDocument doc;
            string configPath;

            if (nugetConfigFile != null)
            {
                // Load existing NuGet.config
                configPath = nugetConfigFile.FullName;
                try
                {
                    doc = XDocument.Load(configPath);
                }
                catch (Exception ex)
                {
                    Log.Warning($"Failed to load NuGet.config at {configPath}: {ex.Message}");
                    return;
                }
            }
            else
            {
                // Create a new NuGet.config in the benchmarked app directory
                configPath = Path.Combine(benchmarkedApp, "NuGet.config");
                doc = CreateNuGetConfig();
                Log.Info($"Creating new NuGet.config at {configPath}");
            }

            var root = doc.Root;
            if (root == null)
            {
                Log.Warning($"Invalid NuGet.config at {configPath}: no root element");
                return;
            }

            // Ensure packageSources section exists
            var packageSources = root.Element("packageSources");
            if (packageSources == null)
            {
                packageSources = new XElement("packageSources");
                root.Add(packageSources);
            }

            // Ensure <clear /> is present to prevent inheriting nuget.org from machine/user-level configs
            if (packageSources.Element("clear") == null)
            {
                packageSources.AddFirst(new XElement("clear"));
            }

            // Track which source keys we actually add (for packageSourceMapping)
            var addedSourceKeys = new List<string>();

            // Add sources if they don't already exist (check by key or URL)
            foreach (var source in _crankNuGetSources)
            {
                var existingByKey = packageSources.Elements("add")
                    .FirstOrDefault(e => string.Equals(e.Attribute("key")?.Value, source.Key, StringComparison.OrdinalIgnoreCase));

                var existingByUrl = packageSources.Elements("add")
                    .FirstOrDefault(e => string.Equals(e.Attribute("value")?.Value, source.Value, StringComparison.OrdinalIgnoreCase));

                if (existingByKey == null && existingByUrl == null)
                {
                    packageSources.Add(new XElement("add",
                        new XAttribute("key", source.Key),
                        new XAttribute("value", source.Value)
                    ));
                    addedSourceKeys.Add(source.Key);
                }
                else if (existingByUrl != null)
                {
                    // Source exists with same URL but different key - use that key for mapping
                    var existingKey = existingByUrl.Attribute("key")?.Value;
                    if (!string.IsNullOrEmpty(existingKey))
                    {
                        addedSourceKeys.Add(existingKey);
                    }
                }
                else
                {
                    // Source exists with same key
                    addedSourceKeys.Add(source.Key);
                }
            }

            // If packageSourceMapping exists, add mappings for our sources
            var packageSourceMapping = root.Element("packageSourceMapping");
            if (packageSourceMapping != null)
            {
                Log.Info($"Found packageSourceMapping in {configPath}, adding mappings for crank sources");

                foreach (var sourceKey in addedSourceKeys)
                {
                    var existingMapping = packageSourceMapping.Elements("packageSource")
                        .FirstOrDefault(e => string.Equals(e.Attribute("key")?.Value, sourceKey, StringComparison.OrdinalIgnoreCase));

                    if (existingMapping == null)
                    {
                        packageSourceMapping.Add(new XElement("packageSource",
                            new XAttribute("key", sourceKey),
                            new XElement("package", new XAttribute("pattern", "*"))
                        ));
                    }
                }
            }

            try
            {
                doc.Save(configPath);
                Log.Info($"Patched NuGet.config at {configPath}");
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to save NuGet.config at {configPath}: {ex.Message}");
            }
        }

        private static List<Dependency> GetDependencies(Job job, string publishFolder, string aspnetcoreversion, string runtimeversion, string projectHash)
        {
            var folder = new DirectoryInfo(publishFolder);
            var assemblyFilenames = folder.GetFiles("*.dll").Select(x => x.FullName).ToArray();

            var dependencies = new List<Dependency>();

            // 1- Gather all version information from any assembly
            // 2- Remove assemblies with same versions as ASP.NET and .NET Core runtime (repository + hash)
            // 3- Update project's dependency
            // 3- Group by Repository url + CommitHash and remove duplicates. Common name prefix is kept.

            foreach (var assemblyFilename in assemblyFilenames)
            {
                try
                {
                    using var assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(assemblyFilename);

                    if (assembly != null)
                    {
                        // Extract version and commit hash

                        var dependency = new Dependency();

                        var informationalVersionAttribute = assembly.CustomAttributes.Where(x => x.AttributeType.Name == nameof(AssemblyInformationalVersionAttribute)).FirstOrDefault();

                        if (informationalVersionAttribute != null)
                        {
                            var argumentValue = informationalVersionAttribute.ConstructorArguments[0].Value.ToString();
                            var versions = argumentValue.Split('+', 2, StringSplitOptions.RemoveEmptyEntries);

                            dependency.Version = versions[0];

                            if (versions.Length > 1)
                            {
                                dependency.CommitHash = versions[1];
                            }
                        }

                        // Use AssemblyFileVersion alternatively

                        if (String.IsNullOrEmpty(dependency.Version))
                        {
                            var fileVersionAttribute = assembly.CustomAttributes.Where(x => x.AttributeType.Name == nameof(AssemblyFileVersionAttribute)).FirstOrDefault();

                            if (fileVersionAttribute != null)
                            {
                                dependency.Version = fileVersionAttribute.ConstructorArguments[0].Value.ToString();
                            }
                        }

                        // Extract Repository Url

                        var respositoryUrlAttribute = assembly.CustomAttributes.Where(x =>
                            x.AttributeType.Name == nameof(AssemblyMetadataAttribute) &&
                            x.ConstructorArguments[0].Value.ToString() == "RepositoryUrl")
                            .FirstOrDefault();

                        if (respositoryUrlAttribute != null)
                        {
                            dependency.RepositoryUrl = respositoryUrlAttribute?.ConstructorArguments[1].Value.ToString();
                        }

                        // Extract CommitHash Url

                        if (String.IsNullOrEmpty(dependency.CommitHash))
                        {
                            var commitHashAttribute = assembly.CustomAttributes.Where(x =>
                                x.AttributeType.Name == nameof(AssemblyMetadataAttribute) &&
                                x.ConstructorArguments[0].Value.ToString() == "CommitHash")
                                .FirstOrDefault();

                            if (commitHashAttribute != null)
                            {
                                dependency.CommitHash = commitHashAttribute?.ConstructorArguments[1].Value.ToString();
                            }
                        }

                        // Prefer RepoOriginalSourceRevisionId if present as it contains the original source repo's commit hash
                        // (e.g., aspnetcore or runtime), rather than the VMR (dotnet/dotnet) commit hash

                        var repoOriginalSourceRevisionIdAttribute = assembly.CustomAttributes.Where(x =>
                            x.AttributeType.Name == nameof(AssemblyMetadataAttribute) &&
                            x.ConstructorArguments[0].Value.ToString() == "RepoOriginalSourceRevisionId")
                            .FirstOrDefault();

                        if (repoOriginalSourceRevisionIdAttribute != null)
                        {
                            dependency.CommitHash = repoOriginalSourceRevisionIdAttribute.ConstructorArguments[1].Value.ToString();
                        }

                        dependency.Names = new[] { Path.GetFileName(assemblyFilename) };

                        dependencies.Add(dependency);
                    }
                }
                catch
                {
                    // Ignore assemblies that fail to load version information
                    // Log.WriteLine($"Could not extract version information from '{Path.GetFileName(assemblyFilename)}': {e.Message}");
                }
            }

            // Remove project, ASP.NET and .NET Core runtime assemblies

            dependencies = dependencies.Where(x => !IsAspNetCoreDependency(x) && !IsNetCoreDependency(x)).ToList();

            // Update project dependency

            var projectDependency = dependencies.FirstOrDefault(IsProjectAssembly);

            if (projectDependency != null)
            {
                if (String.IsNullOrEmpty(projectDependency.CommitHash))
                {
                    projectDependency.CommitHash = projectHash;
                }
            }

            // Group by repository/hash/hash, then reduce names

            var groups = dependencies.GroupBy(x => (x.RepositoryUrl ?? "", x.Version ?? "", x.CommitHash ?? "")).ToArray();

            dependencies.Clear();

            foreach (var g in groups)
            {
                var merged = g.First();
                merged.Names = g.Select(x => x.Names.First()).Distinct().OrderBy(x => x).ToArray();

                dependencies.Add(merged);
            }

            return dependencies;

            bool IsProjectAssembly(Dependency d)
            {
                return d.Names.Any(x => Path.GetFileNameWithoutExtension(x) == Path.GetFileNameWithoutExtension(job.Project ?? ""));
            }

            bool IsAspNetCoreDependency(Dependency d)
            {
                return String.Equals(d.RepositoryUrl, "https://github.com/dotnet/aspnetcore", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(d.Version, aspnetcoreversion, StringComparison.OrdinalIgnoreCase);
            }

            bool IsNetCoreDependency(Dependency d)
            {
                return String.Equals(d.RepositoryUrl, "https://github.com/dotnet/runtime", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(d.Version, runtimeversion, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void PatchRuntimeConfig(Job job, string publishFolder, string aspnetcoreversion, string runtimeversion)
        {
            var folder = new DirectoryInfo(publishFolder);
            var runtimeConfigFilename = folder.GetFiles("*.runtimeconfig.json").FirstOrDefault()?.FullName;

            if (!File.Exists(runtimeConfigFilename))
            {
                Log.Info("Ignoring runtimeconfig.json. File not found.");
                return;
            }

            // File found, we need to update it
            Log.Info($"Patching {Path.GetFileName(runtimeConfigFilename)} ");

            var runtimeObject = JsonNode.Parse(File.ReadAllText(runtimeConfigFilename), documentOptions: JsonParseOptions).AsObject();

            var runtimeOptions = runtimeObject["runtimeOptions"] as JsonObject;

            if (runtimeOptions.ContainsKey("includedFrameworks"))
            {
                Log.Info("Application is self-contained, skipping runtimeconfig.json");
                return;
            }

            // Remove existing "framework" (singular) node
            runtimeOptions.Remove("framework");

            // Create the "frameworks" property instead
            var frameworks = new JsonArray();
            runtimeOptions.TryAdd("frameworks", frameworks);

            frameworks.Add(
                    new JsonObject
                    {
                        ["name"] = "Microsoft.NETCore.App",
                        ["version"] = runtimeversion
                    });
            frameworks.Add(
                    new JsonObject
                    {
                        ["name"] = "Microsoft.AspNetCore.App",
                        ["version"] = aspnetcoreversion
                    });

            File.WriteAllText(runtimeConfigFilename, runtimeObject.ToJsonString(IndentedJsonOptions));
        }

        private static async Task<string> ResolveSdkVersion(string sdkVersion, string targetFramework)
        {
            (_, _, _, var currentSdkVersion) = await GetCurrentVersions(targetFramework);

            if (String.Equals(sdkVersion, "Current", StringComparison.OrdinalIgnoreCase))
            {
                // Fallback to Latest if there is no current version for this TFM

                sdkVersion = string.IsNullOrEmpty(currentSdkVersion)
                    ? await ResolveSdkVersion("Latest", targetFramework)
                    : currentSdkVersion;

                Log.Info($"SDK: {sdkVersion} (Current)");
            }
            else if (String.Equals(sdkVersion, "Latest", StringComparison.OrdinalIgnoreCase))
            {
                var versionPrefix = ExtractVersionPrefix(targetFramework);
                // Pin the coherent RTM build until GA artifacts are available under their stable versions.
                if (versionPrefix == "11.0")
                {
                    sdkVersion = "11.0.100-rtm.26480.113";
                    Log.Info($"SDK: {sdkVersion} (Hard-coded until GA)");
                }
                else if (_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out var supportedVersion))
                {
                    var productsInfo = await GetLatestProductVersions(supportedVersion);
                    sdkVersion = productsInfo["sdk"]["version"].ToString();
                    Log.Info($"SDK: {sdkVersion} (Latest - From Product Commit)");
                }
                else
                {
                    sdkVersion = await GetAspNetSdkVersion();
                    Log.Info($"SDK: {sdkVersion} (Latest - From ASP.NET repository)");
                }
            }
            else if (String.Equals(sdkVersion, "Edge", StringComparison.OrdinalIgnoreCase))
            {
                var versionPrefix = ExtractVersionPrefix(targetFramework);
                if (_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out var supportedVersion))
                {
                    var productsInfo = await GetLatestProductVersions(supportedVersion);
                    sdkVersion = productsInfo["sdk"]["version"].ToString();
                    Log.Info($"SDK: {sdkVersion} (Edge)");
                }
            }
            else
            {
                Log.Info($"SDK: {sdkVersion} (Specific)");
            }

            return sdkVersion;
        }

        private static async Task<string> ResolveRuntimeVersion(string buildToolsPath, string targetFramework, string runtimeVersion)
        {
            (var currentRuntimeVersion, _, _, _) = await GetCurrentVersions(targetFramework);

            var versionPrefix = ExtractVersionPrefix(targetFramework);

            if (String.Equals(runtimeVersion, "Current", StringComparison.OrdinalIgnoreCase))
            {
                // Fallback to Latest if there is no current version for this TFM

                runtimeVersion = string.IsNullOrEmpty(currentRuntimeVersion)
                    ? await ResolveRuntimeVersion(buildToolsPath, targetFramework, "Latest")
                    : currentRuntimeVersion;

                Log.Info($"Runtime: {runtimeVersion} (Current)");
            }
            else if (String.Equals(runtimeVersion, "Latest", StringComparison.OrdinalIgnoreCase))
            {
                // Pin the coherent RTM build until GA artifacts are available under their stable versions.
                if (versionPrefix == "11.0")
                {
                    runtimeVersion = "11.0.0-rtm.26480.113";
                    Log.Info($"Runtime: {runtimeVersion} (Hard-coded until GA)");
                }
                else if (!_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out var supportedVersion))
                {
                    runtimeVersion = currentRuntimeVersion;
                    Log.Info($"Runtime: {runtimeVersion} (Latest - Fallback on Current)");
                }
                else
                {
                    switch (supportedVersion.LatestVersionSource)
                    {
                        case LatestVersionSource.ProductCommit:
                            var productsInfo = await GetLatestProductVersions(supportedVersion);
                            runtimeVersion = productsInfo["runtime"]["version"].ToString();
                            Log.Info($"Runtime: {runtimeVersion} (Latest - From {versionPrefix} SDK)");
                            break;
                        case LatestVersionSource.FlatContainer:
                            runtimeVersion = await GetFlatContainerVersion(GetFlatContainerUrl(supportedVersion, PackageTypes.NetCoreApp), versionPrefix, checkDotnetInstallUrl: true);
                            Log.Info($"Runtime: {runtimeVersion} (Latest - From {versionPrefix} feed)");
                            break;
                        default:
                            runtimeVersion = currentRuntimeVersion;
                            Log.Info($"Runtime: {runtimeVersion} (Latest - Fallback on Current)");
                            break;
                    }
                }
            }
            else if (String.Equals(runtimeVersion, "Edge", StringComparison.OrdinalIgnoreCase))
            {
                if (_supportedDotNetVersionsByVersion.TryGetValue(versionPrefix, out var supportedVersion))
                {
                    runtimeVersion = await GetFlatContainerVersion(GetFlatContainerUrl(supportedVersion, PackageTypes.NetCoreApp), versionPrefix, checkDotnetInstallUrl: true);
                    Log.Info($"Runtime: {runtimeVersion} (Edge - From {versionPrefix} feed)");
                }
                else
                {
                    runtimeVersion = currentRuntimeVersion;
                    Log.Info($"Runtime: {runtimeVersion} (Edge - Fallback on Current)");
                }
            }
            else if (String.Equals(runtimeVersion, "BuildCache", StringComparison.OrdinalIgnoreCase))
            {
                // BuildCache channel: version resolution is deferred to InstallRuntimeFromBuildCacheAsync
                // because it needs to download artifacts. We return a placeholder here.
                runtimeVersion = "BuildCache";
                Log.Info($"Runtime: will be resolved from Build Cache Service");
            }
            else
            {
                // Custom version
                Log.Info($"Runtime: {runtimeVersion} (Specific)");
            }

            return runtimeVersion;
        }

        private static async Task<string> ResolveDesktopVersion(string desktopVersion, string targetFramework)
        {
            (_, var currentDesktopVersion, _, _) = await GetCurrentVersions(targetFramework);

            if (String.Equals(desktopVersion, "Current", StringComparison.OrdinalIgnoreCase))
            {
                // Fallback to Latest if there is no current version for this TFM

                desktopVersion = string.IsNullOrEmpty(currentDesktopVersion)
                    ? await ResolveDesktopVersion("Latest", targetFramework)
                    : currentDesktopVersion;

                Log.Info($"Desktop: {desktopVersion} (Current)");
            }
            else if (String.Equals(desktopVersion, "Latest", StringComparison.OrdinalIgnoreCase))
            {
                desktopVersion = currentDesktopVersion;
                Log.Info($"Desktop: {currentDesktopVersion} (Latest)");
            }
            else if (String.Equals(desktopVersion, "Edge", StringComparison.OrdinalIgnoreCase))
            {
                var productsInfo = await GetLatestProductVersions(_supportedDotNetVersionsByVersion["9.0"]);
                desktopVersion = productsInfo["windowsdesktop"]["version"].ToString();
                Log.Info($"Desktop: {desktopVersion} (Edge)");
            }
            else
            {
                // Custom version
                Log.Info($"Desktop: {desktopVersion} (Specific)");
            }

            return desktopVersion;
        }

        public static async Task<string> GetAspNetSdkVersion()
        {
            var globalJson = await DownloadContentAsync(_aspnetSdkVersionUrl, maxRetries: 5, timeout: 10, cacheDuration: _aspnetSdkVersionCacheDuration);
            var globalObject = JsonNode.Parse(globalJson, documentOptions: JsonParseOptions).AsObject();
            return globalObject["sdk"]["version"].ToString();
        }

        /// <summary>
        /// Retrieves the Current runtime and sdk versions for a tfm
        /// </summary>
        private static async Task<(string Runtime, string Desktop, string AspNet, string Sdk)> GetCurrentVersions(string targetFramework)
        {
            var frameworkVersion = ExtractVersionPrefix(targetFramework); // 6.0
            var metadataUrl = $"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{frameworkVersion}/releases.json";

            try
            {
                var content = await DownloadContentAsync(metadataUrl, cacheDuration: TimeSpan.FromDays(1));
                var index = JsonNode.Parse(content, documentOptions: JsonParseOptions).AsObject();

                var firstRelease = index["releases"]?[0];
                var aspnet = firstRelease?["aspnetcore-runtime"]?["version"]?.ToString();
                var sdk = firstRelease?["sdk"]?["version"]?.ToString();
                var runtime = firstRelease?["runtime"]?["version"]?.ToString();
                var desktop = firstRelease?["windowsdesktop"]?["version"]?.ToString();

                return (runtime, desktop, aspnet, sdk);
            }
            catch
            {
                Log.Info("Could not load release metadata file for current versions");

                return (null, null, null, null);
            }
        }

        /// <summary>
        /// Parses files that contain two lines: a sha and a version
        /// </summary>
        private static async Task<(string version, string hash)> ParseLatestVersionFile(string urlOrFilename)
        {
            var content = urlOrFilename.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? await DownloadContentAsync(urlOrFilename, cacheDuration: TimeSpan.FromHours(1))
                : await File.ReadAllTextAsync(urlOrFilename)
                ;

            using (var sr = new StringReader(content))
            {
                var hash = sr.ReadLine();
                var version = sr.ReadLine();

                return (version, hash);
            }
        }

        private static async Task<bool> DownloadFileAsync(string url, string outputPath, int maxRetries, int timeout = 5, bool throwOnError = true)
        {
            Log.Info($"Downloading {url}");

            HttpResponseMessage response = null;

            for (var i = 0; i < maxRetries; ++i)
            {
                try
                {
                    var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                    response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, cts.Token);
                    response.EnsureSuccessStatusCode();

                    // This probably won't use async IO on windows since the stream
                    // needs to created with the right flags
                    using (var stream = File.Create(outputPath))
                    {
                        // Copy the response stream directly to the file stream
                        await response.Content.CopyToAsync(stream);
                    }

                    return true;
                }
                catch (OperationCanceledException)
                {
                    Log.Info($"Timeout trying to download {url}, attempt {i + 1}");
                }
                catch (HttpRequestException)
                {
                    // No need to retry on a 404
                    if (response != null && response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Info($"Failed to download {url}, attempt {i + 1}, Exception: {ex}");
                }
            }

            if (throwOnError)
            {
                throw new InvalidOperationException($"Failed to download {url} after {maxRetries} attempts");
            }

            return false;
        }

        private static string GetTempDir()
        {
            var temp = Path.Combine(_rootTempDir, Path.GetRandomFileName());

            if (Directory.Exists(temp))
            {
                // Retry
                return GetTempDir();
            }
            else
            {
                Directory.CreateDirectory(temp);
                Log.Info($"Created temp directory '{temp}'");
                return temp;
            }
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                if (!String.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }

                return true;
            }
            catch
            {
                Log.Error($"[ERROR] Could not delete file '{path}'");
            }

            return false;
        }

        private static async Task TryDeleteDirAsync(string path)
        {
            if (String.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                return;
            }

            Log.Info($"Deleting directory '{path}'");

            var retryDelays = new[] { 50, 100, 500, 1000 };

            var success = false;

            foreach (var delay in retryDelays)
            {
                try
                {
                    var dir = new DirectoryInfo(path) { Attributes = FileAttributes.Normal };
                    foreach (var info in dir.GetFileSystemInfos("*", SearchOption.AllDirectories))
                    {
                        info.Attributes = FileAttributes.Normal;
                    }
                    dir.Delete(recursive: true);
                    success = true;
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    Log.Info("Directory not found");
                    break;
                }
                catch
                {
                    Log.Info("Error, retrying ...");

                    await Task.Delay(delay);
                }
            }

            if (!success)
            {
                Log.Error($"[ERROR] Failed to delete directory '{path}'");
            }
        }

        private static string GetDotNetExecutable(string dotnetHome)
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(dotnetHome, "dotnet.exe")
                : Path.Combine(dotnetHome, "dotnet");
        }

        private static async Task<Process> StartProcess(string hostname, string benchmarksRepo, Job job, string dotnetHome, JobContext context)
        {
            var workingDirectory = !String.IsNullOrEmpty(job.Project)
                ? Path.Combine(benchmarksRepo, Path.GetDirectoryName(FormatPathSeparators(job.Project)))
                : benchmarksRepo
                ;

            var executable = GetDotNetExecutable(dotnetHome);

            var projectFileName = Path.Combine(benchmarksRepo, FormatPathSeparators(job.Project));
            var assemblyName = GetAssemblyName(job, projectFileName);

            var benchmarksDll = !String.IsNullOrEmpty(assemblyName)
                ? Path.Combine(workingDirectory, "published", $"{assemblyName}.dll")
                : Path.Combine(workingDirectory, "published")
                ;

            var iis = job.WebHost == WebHost.IISInProcess || job.WebHost == WebHost.IISOutOfProcess;

            // Run scripts before the benchmark is run
            if (!String.IsNullOrEmpty(job.BeforeScript))
            {
                var segments = job.BeforeScript.Split(' ', 2);
                var result = await ProcessUtil.RunAsync(segments[0], segments.Length > 1 ? segments[1] : "", workingDirectory: workingDirectory, log: true, outputDataReceived: text => job.Output.AddLine(text), runAsRoot: false);
            }

            var commandLine = benchmarksDll ?? "";

            if (!String.IsNullOrEmpty(job.Executable))
            {
                executable = job.Executable;

                if (String.Equals(executable, "dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    executable = GetDotNetExecutable(dotnetHome);
                }
                else
                {
                    // we need the full path to run this, as it is not in the path
                    executable = Path.Combine(workingDirectory, executable);
                }

                commandLine = "";
            }
            else if (job.SelfContained)
            {
                workingDirectory = Path.Combine(workingDirectory, "published");

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    executable = Path.Combine(workingDirectory, $"{assemblyName}.exe");
                }
                else
                {
                    executable = Path.Combine(workingDirectory, assemblyName);
                }

                commandLine = "";
            }

            job.BasePath = workingDirectory;

            commandLine += $" {job.Arguments}";

            // BenchmarkDotNet needs the actual cli path to generate its benchmarked app
            commandLine = commandLine.Replace("{{benchmarks-cli}}", executable);

            if (iis)
            {
                Log.Info($"Generating application host config for '{executable} {commandLine}'");

                var apphost = GenerateApplicationHostConfig(job, job.BasePath, executable, commandLine, hostname);
                commandLine = $"-h \"{apphost}\"";
                executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\inetsrv\w3wp.exe");
            }

            // If the platform is Linux, make sure we can run the executable 
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                await ProcessUtil.RunAsync("chmod", $"+x {executable}", log: true);
            }

            // The cgroup limits are set on the root group as .NET is reading these only, and not the ones that it would run inside

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && (job.MemoryLimitInBytes > 0 || job.CpuLimitRatio > 0 || !String.IsNullOrEmpty(job.CpuSet)))
            {
                if (CGroupVersion == null)
                {
                    CGroupVersion = await CGroup.GetCGroupVersionAsync();
                }

                var (cgExec, cgArg) = await CGroupVersion.CreateAsync(job);

                commandLine = $"{cgArg} {executable} {commandLine}";
                executable = cgExec;
            }

            Log.Info($"Invoking executable: {executable}");
            Log.Info($"  Arguments: {commandLine}");
            Log.Info($"  Working directory: {workingDirectory}");

            var process = new Process()
            {
                StartInfo = {
                    FileName = executable,
                    Arguments = commandLine,
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,

                    UseShellExecute = false,
                },
                EnableRaisingEvents = true
            };

            process.StartInfo.Environment.Add("DOTNET_EXE", GetDotNetExecutable(dotnetHome));

            if (job.Collect && OperatingSystem == OperatingSystem.Linux)
            {
                // c.f. https://github.com/dotnet/coreclr/blob/master/Documentation/project-docs/linux-performance-tracing.md#collecting-a-trace
                // The Task library EventSource events are distorting the trace quite a bit.
                // It is better at least for now to turn off EventSource events when collecting linux data.
                // Thus don’t set COMPlus_EnableEventLog = 1
                process.StartInfo.Environment.Add("COMPlus_PerfMapEnabled", "1");
            }

            job.EnvironmentVariables.Add("CRANK_AGENT_URL", $"{_localUrl}");
            job.EnvironmentVariables.Add("CRANK_JOB_ID", $"{job.Id}");
            job.EnvironmentVariables.Add("CRANK_JOB_URL", $"{job.Url}");
            job.EnvironmentVariables.Add("CRANK_JOB_LOCAL_URL", $"{_localUrl}/jobs/{job.Id}");

            foreach (var env in job.EnvironmentVariables)
            {
                Log.Info($"Setting ENV: {env.Key} = {env.Value}");
                process.StartInfo.Environment.Add(env.Key, env.Value);
            }

            var stopwatch = new Stopwatch();

            process.OutputDataReceived += (_, e) =>
            {
                if (e != null && e.Data != null)
                {
                    Log.Info(e.Data);

                    job.Output.AddLine(e.Data);

                    if (job.State == JobState.Starting && !String.IsNullOrEmpty(job.ReadyStateText) && e.Data.IndexOf(job.ReadyStateText, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Log.Info($"Ready state detected, application is now running...");
                        RunAndTrace();
                    }

                    ParseMeasurementOutput(job, job.Output);
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                const string processIdMarker = "##ChildProcessId:";

                if (e != null && e.Data != null)
                {
                    var log = "[STDERR] " + e.Data;

                    Log.Info(log);

                    job.Output.AddLine(log);

                    if (job.State == JobState.Starting && !String.IsNullOrEmpty(job.ReadyStateText) && e.Data.IndexOf(job.ReadyStateText, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Log.Info($"Ready state detected, application is now running...");
                        RunAndTrace();
                    }

                    // Detect the app is wrapping a child process
                    if (e.Data.StartsWith(processIdMarker)
                        && int.TryParse(e.Data.Substring(processIdMarker.Length), out var childProcessId))
                    {
                        Log.Info($"Tracking child process id: {childProcessId}");
                        job.ChildProcessId = childProcessId;
                        stopwatch.Restart();
                    }
                }
            };

            if (job.CollectStartup)
            {
                if (job.Collect || job.Profile && job.ProfileType == Job.PerfViewProfileType)
                {
                    StartCollection(Path.Combine(benchmarksRepo, job.BasePath), job);
                }

                if (job.DotNetTrace || job.Profile && job.ProfileType == Job.DotnetTraceProfileType)
                {
                    StartDotNetTrace(job);
                }

                if (job.Profile && job.ProfileType == Job.UltraProfileType)
                {
                    StartUltra(job);
                }
            }

            process.Exited += (_, e) =>
            {
                // Even though the Exited event has been raised, WaitForExit() must still be called to ensure the output buffers
                // have been flushed before the process is considered completely done.
                process.WaitForExit();
            };

            var cpuList = job.CalculateCpuList();

            // .NET doesn't respect a cpu affinity if a ratio is not set too. https://github.com/dotnet/runtime/issues/94364
            if (!String.IsNullOrWhiteSpace(job.CpuSet))
            {
                process.StartInfo.EnvironmentVariables.Add("DOTNET_PROCESSOR_COUNT", cpuList.Count.ToString(CultureInfo.InvariantCulture));
            }

            stopwatch.Start();
            process.Start();

            var useWindowsLimiter = OperatingSystem == OperatingSystem.Windows && (job.MemoryLimitInBytes > 0 || job.CpuLimitRatio > 0 || !String.IsNullOrWhiteSpace(job.CpuSet));

            if (useWindowsLimiter)
            {
                // Ensure the cpuLimitRatio value is valid
                job.CpuLimitRatio = Math.Clamp(job.CpuLimitRatio, 0, 1);

                var limiter = new WindowsLimiter(process);
                limiter.SetCpuLimits(job.CpuLimitRatio, cpuList);
                limiter.SetMemLimit(job.MemoryLimitInBytes);
                limiter.Apply();

                process.Exited += (sender, e) =>
                {
                    limiter.Dispose();
                };
            }

            job.ProcessId = process.Id;

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // A Console App that has no ReadyStateText should be assumed as started
            if (String.IsNullOrEmpty(job.ReadyStateText) && job.IsConsoleApp)
            {
                RunAndTrace();
            }

            // We try to detect an endpoint is ready if we are running in IIS (no console logs)
            // or if no ReadyStateText is provided and the application is not a ConsoleApp
            if (iis || (String.IsNullOrEmpty(job.ReadyStateText) && !job.IsConsoleApp))
            {
                await WaitToListen(job, hostname);

                RunAndTrace();
            }

            return process;

            void RunAndTrace()
            {
                if (MarkAsRunning(hostname, job, stopwatch))
                {
                    // Don't wait for the counters to be ready as it could get stuck and block the agent
                    var _ = StartCountersAsync(job, context);

                    if (!job.CollectStartup)
                    {
                        if (job.Collect || job.Profile && job.ProfileType == Job.PerfViewProfileType)
                        {
                            StartCollection(Path.Combine(benchmarksRepo, job.BasePath), job);
                        }

                        if (job.DotNetTrace || job.Profile && job.ProfileType == Job.DotnetTraceProfileType)
                        {
                            StartDotNetTrace(job);
                        }

                        if (job.Profile && job.ProfileType == Job.UltraProfileType)
                        {
                            StartUltra(job);
                        }
                    }
                }
            }
        }

        private static async Task StartCountersAsync(Job job, JobContext context)
        {
            if (job.ActiveProcessId == 0)
            {
                throw new ArgumentException($"Undefined process id for '{job.Service}'");
            }
            
            Log.Info($"Starting counters for process {job.ActiveProcessId}");

            var metricsEventSourceSessionId = Guid.NewGuid().ToString();

            var client = new DiagnosticsClient(job.ActiveProcessId);

            var providerNames = job.Counters.Select(x => x.Provider).Distinct().ToArray();

            // Configured providers
            var providerList = new List<EventPipeProvider>();

            providerList.AddRange(providerNames.Select(p =>
                new EventPipeProvider(name: p, eventLevel: EventLevel.Informational,
                    arguments: new Dictionary<string, string>()
                    {
                        { "EventCounterIntervalSec", job.MeasurementsIntervalSec.ToString(CultureInfo.InvariantCulture) }
                    })
                )
            );

            // Custom measurements sent by the benchmark
            providerList.Add(
                new EventPipeProvider(
                    name: "Benchmarks",
                    eventLevel: EventLevel.Verbose)
            );

            // System.Diagnostics.Metrics EventSource supports the new Meter/Instrument APIs

            const long TimeSeriesValues = 0x2;
            var metrics = string.Join(",", providerNames);

            var metricsEventSourceProvider =
                new EventPipeProvider("System.Diagnostics.Metrics", EventLevel.Informational, TimeSeriesValues,
                    new Dictionary<string, string>()
                    {
                        { "SessionId", metricsEventSourceSessionId },
                        { "Metrics", metrics },
                        { "RefreshInterval", job.MeasurementsIntervalSec.ToString() },
                        { "MaxTimeSeries", "10" },
                        { "MaxHistograms", "1000" }
                    }
                );

            providerList.Add(metricsEventSourceProvider);

            context.EventPipeSession = null;

            var retries = 0;
            var retryDelays = new[] { 50, 100, 500, 1000 };
            var maxAttempts = 10;

            while (retries <= 10)
            {
                var retryDelay = retries < retryDelays.Length
                    ? retryDelays[retries]
                    : retryDelays.Last()
                    ;

                try
                {
                    Log.Info("Starting event pipe session");
                    context.EventPipeSession = client.StartEventPipeSession(providerList, requestRundown: false);
                    break;
                }
                catch (ServerNotAvailableException)
                {
                    Log.Error("IPC endpoint not available, retrying...");
                    await Task.Delay(retryDelay);
                }
                catch (EndOfStreamException)
                {
                    Log.Error($"[ERROR] Application stopped before an event pipe session could be created ({job.Service}:{job.Id})");
                    return;
                }
                catch (TimeoutException)
                {
                    Log.Error($"[ERROR] Event pipe session creation timed out. Application might be stopped ({job.Service}:{job.Id})");
                    return;
                }
                catch (Exception e)
                {
                    Log.Error("[ERROR] DiagnosticsClient.StartEventPipeSession() -> " + e.ToString());

                    if (job.State == JobState.Deleting
                        || job.State == JobState.Deleted
                        || job.State == JobState.Stopping
                        || job.State == JobState.Stopped
                        || job.State == JobState.Failed)
                    {
                        return;
                    }

                    await Task.Delay(retryDelay);
                }

                retries++;
            }

            if (retries >= maxAttempts)
            {
                Log.Warning($"[WARNING] Failed to create event pipe client after {maxAttempts} attempts. Counters will be ignored.");
                return;
            }

            context.CountersCompletionSource = new TaskCompletionSource<bool>();

            Log.Info("Event pipe session started");

            // Run asynchronously so it doesn't block the agent
            var streamTask = Task.Run(() =>
            {
                var source = new EventPipeEventSource(context.EventPipeSession.EventStream);

                Log.Info("Event pipe source created");

                source.Dynamic.All += (TraceEvent eventData) =>
                {
                    // We only track event counters for System.Runtime
                    if (eventData.ProviderName == "Benchmarks")
                    {
                        // TODO: Catch all event counters automatically
                        // And configure the filterData in the provider

                        if (eventData.EventName.StartsWith("Measure"))
                        {
                            job.Measurements.Enqueue(new Measurement
                            {
                                Timestamp = eventData.TimeStamp.ToUniversalTime(),
                                Name = eventData.PayloadByName("name").ToString(),
                                Value = eventData.PayloadByName("value")
                            });
                        }
                        else if (eventData.EventName == "Metadata")
                        {
                            job.Metadata.Enqueue(new MeasurementMetadata
                            {
                                Source = "Benchmark",
                                Name = eventData.PayloadByName("name").ToString(),
                                Aggregate = Enum.Parse<Operation>(eventData.PayloadByName("aggregate").ToString(), true),
                                Reduce = Enum.Parse<Operation>(eventData.PayloadByName("reduce").ToString(), true),
                                ShortDescription = eventData.PayloadByName("shortDescription").ToString(),
                                LongDescription = eventData.PayloadByName("longDescription").ToString(),
                                Format = eventData.PayloadByName("format").ToString(),
                            });
                        }
                    }
                    else if (eventData.ProviderName == "System.Diagnostics.Metrics")
                    {
                        var sessionId = (string)eventData.PayloadValue(0);

                        var m = new Measurement
                        {
                            Timestamp = eventData.TimeStamp.ToUniversalTime()
                        };

                        // Used when debugging metrics only
                        // Log.Warning($"sessionId: {sessionId} eventName: {eventData.EventName} meterName: {eventData.PayloadValue(1)} intrumentName: {eventData.PayloadValue(3)}");

                        if (sessionId == metricsEventSourceSessionId)
                        {
                            string meterName, instrumentName, valueText;

                            switch (eventData.EventName)
                            {
                                case "GaugeValuePublished":
                                case "CounterRateValuePublished":
                                case "UpDownCounterRateValuePublished":

                                    meterName = (string)eventData.PayloadValue(1);
                                    instrumentName = (string)eventData.PayloadValue(3);
                                    valueText = (string)eventData.PayloadValue(6);

                                    // The value might be an empty string indicating no measurement was provided this collection interval
                                    if (double.TryParse(valueText, NumberStyles.Number | NumberStyles.Float, CultureInfo.InvariantCulture, out var rate))
                                    {
                                        m.Name = instrumentName;
                                        m.Value = rate;
                                        job.Measurements.Enqueue(m);
                                    }
                                    break;

                                case "HistogramValuePublished":
                                    meterName = (string)eventData.PayloadValue(1);
                                    instrumentName = (string)eventData.PayloadValue(3);
                                    valueText = (string)eventData.PayloadValue(6);

                                    var quantiles = ParseQuantiles(valueText);

                                    foreach ((var key, var val) in quantiles)
                                    {
                                        m.Name = $"{instrumentName}-{(int)key * 100}";
                                        m.Value = val;
                                        job.Measurements.Enqueue(m);
                                    }
                                    break;
                            }
                        }
                    }
                    else if (eventData.EventName.Equals("EventCounters"))
                    {
                        var payloadVal = (IDictionary<string, object>)(eventData.PayloadValue(0));
                        var payloadFields = (IDictionary<string, object>)(payloadVal["Payload"]);

                        var counterName = payloadFields["Name"].ToString();

                        // Skip value if the provider is unknown
                        if (!providerNames.Contains(eventData.ProviderName, StringComparer.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        // TODO: optimize by pre-computing a searchable structure
                        var counter = job.Counters.FirstOrDefault(x => x.Provider.Equals(eventData.ProviderName, StringComparison.OrdinalIgnoreCase) && x.Name.Equals(counterName, StringComparison.OrdinalIgnoreCase));

                        if (counter == null)
                        {
                            // The counter is not tracked
                            return;
                        }

                        var measurement = new Measurement();

                        measurement.Name = counter.Measurement;

                        switch (payloadFields["CounterType"])
                        {
                            case "Sum":
                                measurement.Value = payloadFields["Increment"];
                                break;
                            case "Mean":
                                measurement.Value = payloadFields["Mean"];
                                break;
                            default:
                                Log.Info($"Unknown CounterType: {payloadFields["CounterType"]}");
                                break;
                        }

                        measurement.Timestamp = eventData.TimeStamp.ToUniversalTime();

                        job.Measurements.Enqueue(measurement);
                    }
                };

                try
                {
                    Log.Info($"Processing event pipe source ({job.Service}:{job.Id})...");
                    source.Process();
                    Log.Info($"Event pipe source stopped ({job.Service}:{job.Id})");
                }
                catch (Exception e) when (e is not ObjectDisposedException)
                {
                    if (e.Message == "Read past end of stream.")
                    {
                        // Expected if the process has exited by itself
                        // and the event pipe is till trying to read from it
                        Log.Warning($"[WARNING] Event pipe reading an exited process");
                    }
                    else
                    {
                        Log.Error(e, "[ERROR] source.Process()");
                    }
                }
            });

            var stopTask = Task.Run(async () =>
            {
                Log.Info($"Waiting for event pipe session to stop ({job.Service}:{job.Id})...");

                await Task.WhenAny(streamTask, context.CountersCompletionSource.Task);

                Log.Info($"Stopping event pipe session ({job.Service}:{job.Id})...");

                if (streamTask.IsCompleted)
                {
                    Log.Info($"Reason: event pipe source has ended");
                }

                if (context.CountersCompletionSource.Task.IsCompleted)
                {
                    Log.Info($"Reason: counters are being stopped");
                }

                try
                {
                    // It also interrupts the source.Process() blocking operation
                    await context.EventPipeSession.StopAsync(default);
                    Log.Info($"Event pipe session stopped ({job.Service}:{job.Id})");
                }
                catch (ServerNotAvailableException)
                {
                    Log.Info($"Event pipe session interrupted, application has already exited ({job.Service}:{job.Id})");
                }
                catch (Exception e)
                {
                    Log.Info($"Event pipe session failed stopping ({job.Service}:{job.Id}): {e}");
                }
                finally
                {
                    context.EventPipeSession.Dispose();
                    context.EventPipeSession = null;
                }
            });

            var machineCountersController = MachineCountersController
                .Build(job)
                .RegisterCounters();

            context.CountersTask = Task.WhenAll(
                streamTask, machineCountersController.RunStreamCountersTask(),
                stopTask, machineCountersController.RunStopCountersTask(context.CountersCompletionSource.Task)
            );

            await context.CountersTask;

            // The event pipe session needs to be disposed after the source is interrupted
            machineCountersController?.Dispose();
            machineCountersController = null;
            context.EventPipeSession?.Dispose();
            context.EventPipeSession = null;

            Log.Info($"Event pipes terminated ({job.Service}:{job.Id})");
        }

        private static void StartCollection(string workingDirectory, Job job)
        {
            if (OperatingSystem == OperatingSystem.Windows)
            {
                job.PerfViewTraceFile = Path.GetTempFileName();
                var perfViewArguments = new Dictionary<string, string>();

                if (!String.IsNullOrEmpty(job.CollectArguments))
                {
                    foreach (var tuple in job.CollectArguments.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var values = tuple.Split(new char[] { '=' }, 2);
                        perfViewArguments[values[0]] = values.Length > 1 ? values[1] : "";
                    }
                }

                _startPerfviewArguments = $"";

                foreach (var customArg in perfViewArguments)
                {
                    var value = String.IsNullOrEmpty(customArg.Value) ? "" : $"={customArg.Value}";
                    _startPerfviewArguments += $" /{customArg.Key}{value}";
                }

                var logFilename = Path.Combine(workingDirectory, "perfview.log");

                var success = RunPerfview($"start /AcceptEula /NoGui /LogFile:\"{logFilename}\" {_startPerfviewArguments} \"{job.PerfViewTraceFile}\"", workingDirectory);
                Log.Info($"Starting PerfView {_startPerfviewArguments}");

                if (!success)
                {
                    // PerfView could not start
                    Log.Info($"PerfView failed.");
                    Log.Info($"{job.State} -> Failed ({job.Service}:{job.Id})");

                    if (File.Exists(logFilename))
                    {
                        var perfviewLog = File.ReadAllText(logFilename);

                        Log.Info(perfviewLog);
                        job.Error = perfviewLog;
                    }

                    job.State = JobState.Failed;
                }

                // PerfView adds ".etl.zip" to the requested filename
                job.PerfViewTraceFile = job.PerfViewTraceFile + ".etl.zip";
            }
            else
            {
                var perfViewArguments = new Dictionary<string, string>();

                if (!String.IsNullOrEmpty(job.CollectArguments))
                {
                    foreach (var tuple in job.CollectArguments.Split(';'))
                    {
                        var values = tuple.Split(new char[] { '=' }, 2);
                        perfViewArguments[values[0]] = values.Length > 1 ? values[1] : "";
                    }
                }

                var perfviewArguments = "collect benchmarks";

                foreach (var customArg in perfViewArguments)
                {
                    var value = String.IsNullOrEmpty(customArg.Value) ? "" : $" {customArg.Value.ToLowerInvariant()}";
                    perfviewArguments += $" -{customArg.Key}{value}";
                }

                job.PerfViewTraceFile = Path.Combine(job.BasePath, "benchmarks.trace.zip");
                perfCollectProcess = RunPerfcollect(perfviewArguments, workingDirectory);
            }
        }

        private static void StartDotNetTrace(Job job)
        {
            job.PerfViewTraceFile = Path.Combine(job.BasePath, "trace.nettrace");

            dotnetTraceManualReset = new ManualResetEvent(false);

            var mode = (job.DotNetTraceCollectMode ?? "default").Trim().ToLowerInvariant();
            switch (mode)
            {
                case "":
                case "default":
                    // In-process EventPipe via DiagnosticsClient (today's behavior).
                    dotnetTraceTask = Collect(
                        dotnetTraceManualReset,
                        job.ActiveProcessId,
                        new FileInfo(job.PerfViewTraceFile),
                        job.DotNetTraceBufferSizeMB,
                        job.DotNetTraceRequestRundown,
                        job.DotNetTraceProviders,
                        TimeSpan.MaxValue);
                    break;

                case "collect":
                    dotnetTraceTask = CollectViaDotNetTraceCliAsync(
                        job, dotnetTraceManualReset, "collect", new FileInfo(job.PerfViewTraceFile));
                    break;

                case "collect-linux":
                    // The mode string and the collect-linux host prerequisites
                    // (Linux, root, kernel >= 6.4) are validated up front when the
                    // job is accepted (see ValidateDotNetTraceOptions), so by the
                    // time we get here the prerequisites are known to be met.
                    dotnetTraceTask = CollectViaDotNetTraceCliAsync(
                        job, dotnetTraceManualReset, "collect-linux", new FileInfo(job.PerfViewTraceFile));
                    break;

                default:
                    // Defensive only: ValidateDotNetTraceOptions rejects unknown
                    // modes at job acceptance, so this is unreachable in practice.
                    var err = $"Unknown DotNetTraceCollectMode '{job.DotNetTraceCollectMode}'. Valid values: default, collect, collect-linux.";
                    Log.Error(err);
                    job.Error = string.IsNullOrEmpty(job.Error) ? err : (job.Error + Environment.NewLine + err);
                    dotnetTraceTask = Task.FromResult(-1);
                    dotnetTraceManualReset.Set();
                    break;
            }
        }

        // Validates dotnet-trace options that can be checked at job-acceptance
        // time -- before any asset restore, clone/build, or app launch -- so a
        // misconfigured job fails fast instead of after a full startup. Returns
        // (true, null) when there is nothing to collect or the options are valid,
        // or (false, <error text>) when the job should be failed. For
        // collect-linux this also runs the host prerequisite check (Linux, root,
        // kernel >= 6.4); those are properties of the agent host, so checking
        // them here is strictly earlier than -- and equivalent to -- the old
        // check inside StartDotNetTrace.
        internal static (bool ok, string error) ValidateDotNetTraceOptions(Job job)
        {
            // Nothing to validate unless dotnet-trace collection is requested.
            if (!(job.DotNetTrace || (job.Profile && job.ProfileType == Job.DotnetTraceProfileType)))
            {
                return (true, null);
            }

            var mode = (job.DotNetTraceCollectMode ?? "default").Trim().ToLowerInvariant();
            switch (mode)
            {
                case "":
                case "default":
                case "collect":
                    return (true, null);

                case "collect-linux":
                    // Hard fail per design: no silent fallback to `collect`.
                    return ValidateCollectLinuxPrerequisites();

                default:
                    return (false, $"Unknown DotNetTraceCollectMode '{job.DotNetTraceCollectMode}'. Valid values: default, collect, collect-linux.");
            }
        }

        private static void StartUltra(Job job)
        {
            profileManualReset = new ManualResetEvent(false);
            profileTask = ProfileUltra(job);
        }

        private static async Task ProfileUltra(Job job)
        {
            var traceBaseFilename = "trace";

            var collectingTask = ProcessUtil.RunAsync("dotnet.exe", $"{_ultraPath} -- profile {job.ActiveProcessId} -o {traceBaseFilename} {job.ProfileArguments}", workingDirectory: job.BasePath, log: true, runAsRoot: true, onStop: (code) => Log.Warning("Process stopped with code " + code.ToString()));

            while (!profileManualReset.WaitOne(0))
            {
                await Task.Delay(1000);
            }

            try
            {
                await collectingTask;
            }
            catch (Exception ex)
            {
                Log.Info($"Tracing failed with exception {ex}");
            }

            Log.Warning("Collection ended...");

            // Ultra saved the trace in the working directory which was set to `job.BasePath`
            job.PerfViewTraceFile = Path.Combine(job.BasePath, $"{traceBaseFilename}.json.gz");
                
            if (File.Exists(job.PerfViewTraceFile))
            {
                Log.Info($"Trace file '{job.PerfViewTraceFile}' was created");
            }
            else
            {
                Log.Info($"Trace file '{job.PerfViewTraceFile}' was not found");
            }

            Log.Info($"Tracing finalized");
        }

        private static async Task UseMonoRuntimeAsync(string runtimeVersion, string outputFolder, string mode)
        {
            if (String.IsNullOrEmpty(mode))
            {
                return;
            }

            if (NuGetVersion.Parse(runtimeVersion).Major >= 12)
            {
                throw new InvalidOperationException($"Mono runtime packs are not available for .NET 12 and later. Omit {nameof(Job.UseMonoRuntime)} to use CoreCLR, or select an earlier runtime version.");
            }

            var pkgNameSuffix = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "arm64"
                : "x64"
                ;

            try
            {
                var packageName = "";

                switch (mode)
                {
                    case "jit":
                        packageName = $"Microsoft.NETCore.App.Runtime.Mono.linux-{pkgNameSuffix}".ToLowerInvariant();
                        break;
                    case "llvm-jit":
                    case "llvm-aot":
                        packageName = $"Microsoft.NETCore.App.Runtime.Mono.LLVM.AOT.linux-{pkgNameSuffix}".ToLowerInvariant();
                        break;
                    default:
                        throw new Exception("Invalid mono runtime moniker: " + mode);
                }

                var runtimePath = Path.Combine(_rootTempDir, "RuntimePackages", $"{packageName}.{runtimeVersion}.nupkg");

                // Ensure the folder already exists
                Directory.CreateDirectory(Path.GetDirectoryName(runtimePath));

                if (!File.Exists(runtimePath))
                {
                    Log.Info($"Downloading mono runtime package");

                    var found = false;
                    foreach (var feed in _runtimeFeedUrls)
                    {
                        var url = $"{feed}/{packageName}/{runtimeVersion}/{packageName}.{runtimeVersion}.nupkg";

                        if (await DownloadFileAsync(url, runtimePath, maxRetries: 3, timeout: 60, throwOnError: false))
                        {
                            found = true;
                            break;
                        }
                        else
                        {
                            continue;
                        }
                    }

                    if (!found)
                    {
                        throw new Exception("Mono runtime package not found");
                    }
                }
                else
                {
                    Log.Info($"Found mono runtime package at '{runtimePath}'");
                }

                using (var archive = ZipFile.OpenRead(runtimePath))
                {
                    var systemCoreLib = archive.GetEntry($"runtimes/linux-{pkgNameSuffix}/native/System.Private.CoreLib.dll");
                    systemCoreLib.ExtractToFile(Path.Combine(outputFolder, "System.Private.CoreLib.dll"), true);

                    var libcoreclr = archive.GetEntry($"runtimes/linux-{pkgNameSuffix}/native/libcoreclr.so");
                    libcoreclr.ExtractToFile(Path.Combine(outputFolder, "libcoreclr.so"), true);
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "ERROR: Failed to download mono runtime. ");
                throw;
            }
        }

        private static async Task AOT4Mono(string dotnetSdkVersion, string runtimeVersion, string outputFolder)
        {
            var pkgNameSuffix = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "arm64"
                : "x64"
                ;

            var fileName = "/bin/bash";

            //Download dotnet sdk package
            var dotnetMonoRootPath = Path.Combine(_rootTempDir, "dotnet-mono");
            var dotnetMonoPath = Path.Combine(_rootTempDir, "dotnet-mono", $"dotnet-sdk-{dotnetSdkVersion}-linux-{pkgNameSuffix}.tar.gz");
            var dotnetMonoExePath = Path.Combine(_rootTempDir, "dotnet-mono", "dotnet");
            var packageName = $"Microsoft.NETCore.App.Runtime.Mono.LLVM.AOT.linux-{pkgNameSuffix}".ToLowerInvariant();
            var runtimePath = Path.Combine(_rootTempDir, "RuntimePackages", $"{packageName}.{runtimeVersion}.nupkg");
            var llvmExtractDir = Path.Combine(Path.GetDirectoryName(runtimePath), "mono-llvm");

            // Get dotnet sdk
            if (!File.Exists(dotnetMonoPath) || !File.Exists(dotnetMonoExePath))
            {
                if (Directory.Exists(dotnetMonoRootPath))
                {
                    Log.Info("Deleting dotnet-mono folder...");
                    Directory.Delete(dotnetMonoRootPath, true);
                }
                Log.Info("Creating dotnet-mono folder...");
                Directory.CreateDirectory(dotnetMonoRootPath);

                Log.Info("Downloading dotnet skd package for mono AOT...");

                var found = false;

                if (!TryGetAzureFeedForPackage(PackageTypes.Sdk, dotnetSdkVersion, out var dotnetFeed))
                {
                    throw new InvalidOperationException();
                }

                var url = $"{dotnetFeed}/Sdk/{dotnetSdkVersion}/dotnet-sdk-{dotnetSdkVersion}-linux-{pkgNameSuffix}.tar.gz";

                if (await DownloadFileAsync(url, dotnetMonoPath, maxRetries: 3, timeout: 60, throwOnError: false))
                {
                    found = true;
                }

                if (!found)
                {
                    throw new Exception($"Failed to download dotnet sdk package from {url}");
                }
                else
                {
                    var strCmdTar = $"tar -xf dotnet-sdk-{dotnetSdkVersion}-linux-{pkgNameSuffix}.tar.gz";
                    var resultTar = await ProcessUtil.RunAsync(fileName,
                        ConvertCmd2Arg(strCmdTar),
                        workingDirectory: dotnetMonoRootPath,
                        log: true);
                }
            }
            else
            {
                Log.Info($"Found local dotnet skd for mono.");
            }

            // Get LLVM executables
            if (!File.Exists(Path.Combine(llvmExtractDir, "llc")) || !File.Exists(Path.Combine(llvmExtractDir, "opt")))
            {
                Log.Info($"Extracting llvm executables to local dotnet-mono location...");

                if (Directory.Exists(llvmExtractDir))
                {
                    Directory.Delete(llvmExtractDir, true);
                }

                Directory.CreateDirectory(llvmExtractDir);

                using (var archive = ZipFile.OpenRead(runtimePath))
                {
                    var llcExe = archive.GetEntry($"runtimes/linux-{pkgNameSuffix}/native/llc");
                    llcExe.ExtractToFile(Path.Combine(llvmExtractDir, "llc"), true);

                    var optExe = archive.GetEntry($"runtimes/linux-{pkgNameSuffix}/native/opt");
                    optExe.ExtractToFile(Path.Combine(llvmExtractDir, "opt"), true);
                }

                var strCmdChmod = "chmod +x opt llc";
                var resultChmod = await ProcessUtil.RunAsync(
                    fileName, ConvertCmd2Arg(strCmdChmod),
                    workingDirectory: llvmExtractDir,
                    log: true);
            }
            else
            {
                Log.Info($"Found LLVM executables.");
            }

            Log.Info("Copy over mono runtime...");

            var strCmdGetVer = "./dotnet --list-runtimes | grep -i \"Microsoft.NETCore.App\"";
            var resultGetVer = await ProcessUtil.RunAsync(
                fileName,
                ConvertCmd2Arg(strCmdGetVer),
                workingDirectory: dotnetMonoRootPath,
                log: true,
                captureOutput: true);

            var MicrosoftNETCoreAppPackageVersion = resultGetVer.StandardOutput.Split(' ')[1];
            File.Copy(Path.Combine(outputFolder, "System.Private.CoreLib.dll"), Path.Combine(dotnetMonoRootPath, "shared", "Microsoft.NETCore.App", MicrosoftNETCoreAppPackageVersion, "System.Private.CoreLib.dll"), true);
            File.Copy(Path.Combine(outputFolder, "libcoreclr.so"), Path.Combine(dotnetMonoRootPath, "shared", "Microsoft.NETCore.App", MicrosoftNETCoreAppPackageVersion, "libcoreclr.so"), true);

            Log.Info("Pre-compile assemblies inside publish folder");

            var aotOption = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "mcpu=native,mattr=crypto,mattr=crc"
            : "mcpu=native,mattr=sse4.2,mattr=popcnt,mattr=lzcnt,mattr=bmi,mattr=bmi2,mattr=pclmul,mattr=aes"
            ;
            var strCmdPreCompile = $@"for assembly in {outputFolder}/*.dll; do
                                        MONO_ENV_OPTIONS=--aot=llvm,llvm-path={llvmExtractDir},{aotOption} ./dotnet $assembly;
                                    done";
            var resultPreCompile = await ProcessUtil.RunAsync(fileName, ConvertCmd2Arg(strCmdPreCompile),
                                                workingDirectory: dotnetMonoRootPath,
                                                log: true,
                                                captureOutput: true);
        }

        private static string ConvertCmd2Arg(string cmd)
        {
            cmd.Replace("\"", "\"\"");
            var result = $"-c \"{cmd}\"";
            return result;
        }

        private static bool MarkAsRunning(string hostname, Job job, Stopwatch stopwatch)
        {
            // Already executed this method?
            if (job.State == JobState.Running)
            {
                return false;
            }

            job.StartupMainMethod = stopwatch.Elapsed;

            job.Measurements.Enqueue(new Measurement
            {
                Name = Measurements.BenchmarksStartTime,
                Timestamp = DateTime.UtcNow,
                Value = stopwatch.ElapsedMilliseconds
            });
            BenchmarksEventSource.Start();

            Log.Info($"Running job '{job.Service}' ({job.Id})");
            job.Url = ComputeServerUrl(hostname, job);

            // Mark the job as running to allow the Client to start the test
            Log.Info($"{job.State} -> Running ({job.Service}:{job.Id})");
            job.State = JobState.Running;

            return true;
        }

        private static string GenerateApplicationHostConfig(Job job, string publishedFolder, string executable, string arguments,
            string hostname)
        {
            void SetAttribute(XDocument doc, string path, string name, string value)
            {
                var element = doc.XPathSelectElement(path);
                if (element == null)
                {
                    throw new InvalidOperationException("Element not found");
                }

                element.SetAttributeValue(name, value);
            }

            using (var resourceStream = Assembly.GetCallingAssembly().GetManifestResourceStream("Microsoft.Crank.Agent.applicationHost.config"))
            {
                var applicationHostConfig = XDocument.Load(resourceStream);
                SetAttribute(applicationHostConfig, "/configuration/system.webServer/aspNetCore", "processPath", executable);
                SetAttribute(applicationHostConfig, "/configuration/system.webServer/aspNetCore", "arguments", arguments);

                var ancmPath = Path.Combine(publishedFolder, "x64\\aspnetcorev2.dll");
                SetAttribute(applicationHostConfig, "/configuration/system.webServer/globalModules/add[@name='AspNetCoreModuleV2']", "image", ancmPath);

                SetAttribute(applicationHostConfig, "/configuration/system.applicationHost/sites/site/bindings/binding", "bindingInformation", $"*:{job.Port}:");
                SetAttribute(applicationHostConfig, "/configuration/system.applicationHost/sites/site/application/virtualDirectory", "physicalPath", job.BasePath);
                //\runtimes\win-x64\nativeassets\netcoreapp2.1\aspnetcorerh.dll

                if (job.WebHost == WebHost.IISInProcess)
                {
                    SetAttribute(applicationHostConfig, "/configuration/system.webServer/aspNetCore", "hostingModel", "inprocess");
                }

                var fileName = executable + ".apphost.config";
                applicationHostConfig.Save(fileName);

                // The SDK generates a web.config file on publish, which will conflict with apphost.config
                try
                {
                    File.Delete(Path.Combine(publishedFolder, "web.config"));
                }
                catch (Exception)
                {
                }

                // But if a specific web.benchmnarks.config is provided, use it
                try
                {
                    File.Move(Path.Combine(publishedFolder, "web.config"), Path.Combine(publishedFolder, "web.benchmarks.config"));
                }
                catch (Exception)
                {
                }

                return fileName;
            }
        }

        private static void MeasureCpuStats(string cpuStat, Job job)
        {
            // docker exec -it benchmarks_nodejs-2 cat /sys/fs/cgroup/cpu/cpu.stat


            // nr_periods 3
            // nr_throttled 3
            // throttled_time 258313264

            long nrPeriods = 0, nrThrottled = 0, throttledTime = 0;

            using (var sr = new StringReader(cpuStat))
            {
                var line = sr.ReadLine();

                while (line != null)
                {
                    if (line.StartsWith("nr_periods"))
                    {
                        long.TryParse(line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).Last(), out nrPeriods);
                    }

                    if (line.StartsWith("nr_throttled"))
                    {
                        long.TryParse(line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).Last(), out nrThrottled);
                    }

                    if (line.StartsWith("throttled_time"))
                    {
                        long.TryParse(line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).Last(), out throttledTime);
                    }

                    line = sr.ReadLine();
                }
            }

            job.Measurements.Enqueue(new Measurement
            {
                Name = Measurements.BenchmarksCpuPeriodsTotal,
                Timestamp = DateTime.UtcNow,
                Value = nrPeriods
            });

            job.Measurements.Enqueue(new Measurement
            {
                Name = Measurements.BenchmarksCpuPeriodsThrottled,
                Timestamp = DateTime.UtcNow,
                Value = nrThrottled
            });

            job.Measurements.Enqueue(new Measurement
            {
                Name = Measurements.BenchmarksCpuThrottled,
                Timestamp = DateTime.UtcNow,
                Value = throttledTime
            });

        }

        private static async Task<long> GetSwapBytesAsync()
        {
            var result = await ProcessUtil.RunAsync("cat", "/proc/meminfo", throwOnError: false, captureOutput: true);

            // SwapTotal:       8388604 kB
            // SwapFree:        8310012 kB

            long swapTotal = 0, swapFree = 0;
            bool totalFound = false, freeFound = false;

            using (var sr = new StringReader(result.StandardOutput))
            {
                var line = sr.ReadLine();

                while (line != null && !(totalFound && freeFound))
                {
                    if (line.StartsWith("SwapTotal"))
                    {
                        totalFound = true;
                        swapTotal = ParseMeminfo(line);
                    }

                    if (line.StartsWith("SwapFree"))
                    {
                        freeFound = true;
                        swapFree = ParseMeminfo(line);
                    }

                    line = sr.ReadLine();
                }
            }

            if (!totalFound || !freeFound)
            {
                return -1;
            }

            var swapkB = swapTotal - swapFree;

            return swapkB * 1024;

            long ParseMeminfo(string line)
            {
                return long.Parse(line.Split(':', StringSplitOptions.RemoveEmptyEntries)[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
            }
        }

        private static string ComputeServerUrl(string hostname, Job job)
        {
            var scheme = (job.Scheme == Scheme.H2 || job.Scheme == Scheme.Https) ? "https" : "http";
            return $"{scheme}://{hostname}:{job.Port}/{job.Path.TrimStart('/')}";
        }

        private static string GetRepoName(Source source)
        {
            if (string.IsNullOrEmpty(source.Repository))
            {
                return "";
            }

            // Attempt to parse a string like
            // - http://<host>.com/<user>/<repo>.git OR
            // - http://<host>.com/<user>/<repo>
            var repository = source.Repository;
            var lastSlash = repository.LastIndexOf('/');
            var dot = repository.LastIndexOf('.');

            if (lastSlash == -1)
            {
                throw new InvalidOperationException($"Couldn't parse repository name from {source.Repository}");
            }

            var start = lastSlash + 1; // +1 to skip over the slash.
            var name = dot > lastSlash ? repository.Substring(start, dot - start) : repository.Substring(start);
            return name;
        }

        private static async Task<string> DownloadContentAsync(string url, int maxRetries = 3, int timeout = 5, TimeSpan? cacheDuration = null)
        {
            if (cacheDuration != null)
            {
                Logger.Debug($"Reading '{url}' from cache");

                return await _fileContentCache.GetOrCreateAsync((url, cacheDuration), async entry =>
                {
                    var content = await DownloadContentAsync(url, maxRetries, timeout, null);
                    entry.AbsoluteExpirationRelativeToNow = cacheDuration;
                    entry.Size = content.Length;

                    return content;
                });
            }

            Logger.Debug($"Downloading '{url}'");

            for (var i = 0; i < maxRetries; ++i)
            {
                try
                {
                    var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                    return await _httpClient.GetStringAsync(url);
                }
                catch (Exception e)
                {
                    Logger.Error(e, $"Error while downloading {url}:");
                }
            }

            throw new ApplicationException($"Error while downloading {url} after {maxRetries} attempts");
        }

        private static bool TryGetAzureFeedForPackage(PackageTypes runtime, string version, out string dotnetFeed)
        {
            dotnetFeed = null;

            const string internalFeed = "https://ci.dot.net/public";
            const string publicFeed = "https://builds.dotnet.microsoft.com/dotnet";

            string[] dotnetFeeds = version.StartsWith(DefaultFeedTargetFramework)
                ? [internalFeed, publicFeed] // for vnext and preview versions we check on the internal feed first
                : [publicFeed, internalFeed] // for older versions odds are that we are looking for a public package
                ;

            foreach (var feed in dotnetFeeds)
            {
                // packageIndexUrl -> https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet6/nuget/v3/flat2/[packageName]/index.json
                // e.g., https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet6/nuget/v3/flat2/Microsoft.AspNetCore.App.Runtime.linux-x64/index.json
                // actual package url -> https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet6/nuget/v3/flat2/[packageName]/[version]/[packageName].[version].nupkg

                // https://dotnetcli.blob.core.windows.net/dotnet
                // https://dotnetcli.blob.core.windows.net/dotnet/Runtime/main/latest.version
                // aspnetcore: https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/6.0.0-preview.5.21220.5/aspnetcore-runtime-6.0.0-preview.5.21220.5-win-x64.zip
                // dotnet: https://builds.dotnet.microsoft.com/dotnet/Runtime/6.0.0-preview.5.21220.8/dotnet-runtime-6.0.0-preview.5.21220.8-win-x64.zip

                var urlPattern = runtime switch
                {
                    PackageTypes.Sdk => "{3}/Sdk/{0}/dotnet-sdk-{0}-{1}.{2}",
                    PackageTypes.AspNetCore => "{3}/aspnetcore/Runtime/{0}/aspnetcore-runtime-{0}-{1}.{2}",
                    PackageTypes.NetCoreApp => "{3}/Runtime/{0}/dotnet-runtime-{0}-{1}.{2}",
                    PackageTypes.WindowsDesktop => "{3}/Runtime/{0}/windowsdesktop-runtime-{0}-{1}.{2}",
                    _ => throw new InvalidOperationException()
                };

                var extension = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? "zip"
                    : "tar.gz"
                    ;

                dotnetFeed = feed;

                var download_link = String.Format(urlPattern, version, GetPlatformMoniker(), extension, dotnetFeed);

                Log.Info($"Checking package: {download_link}");

                using var httpMessage = new HttpRequestMessage(HttpMethod.Head, download_link);
                httpMessage.Headers.IfModifiedSince = DateTime.Now;

                using var response = _httpClient.Send(httpMessage);

                // If the file exists, it will return a 304, otherwise a 404
                // Some servers ignore the IfModifiedSince header, so check for success too
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified)
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<string> GetFlatContainerVersion(string packageIndexUrl, string versionPrefix, bool checkDotnetInstallUrl = false)
        {
            var packageIndex = await DownloadContentAsync(packageIndexUrl, cacheDuration: TimeSpan.FromHours(1));
            var root = JsonNode.Parse(packageIndex, documentOptions: JsonParseOptions).AsObject();

            var matchingVersions = root["versions"]
                .AsArray()
                .Select(x => x.ToString())
                // Unlisting these versions manually as they are breaking the order of 5.0.0-alpha.X
                .Where(x => !x.StartsWith("5.0.0-alpha1"))
                .Where(t => t.StartsWith(versionPrefix))
                .Select(x => new NuGetVersion(x))
                .ToArray()
                ;

            // Extract the highest version
            var latest = matchingVersions.OrderByDescending(v => v, VersionComparer.Default);

            if (!checkDotnetInstallUrl)
            {
                return latest.FirstOrDefault()?.OriginalVersion;
            }

            var runtimeType = packageIndexUrl.Contains("Microsoft.AspNetCore.App.Runtime", StringComparison.OrdinalIgnoreCase)
                ? PackageTypes.AspNetCore
                : PackageTypes.NetCoreApp
                ;

            foreach (var nugetVersion in latest.Take(3))
            {
                var version = nugetVersion.OriginalVersion;

                if (TryGetAzureFeedForPackage(runtimeType, version, out _))
                { 
                    return version;
                }
                else
                {
                    Log.Info($"Package not available: {runtimeType} version {version}");
                }
            }

            // If not seems available fallback to the latest one, just to return a result
            return latest.FirstOrDefault()?.OriginalVersion;
        }

        // Compares just the repository name
        private class SourceRepoComparer : IEqualityComparer<Source>
        {
            public static readonly SourceRepoComparer Instance = new SourceRepoComparer();

            public bool Equals(Source x, Source y)
            {
                return string.Equals(GetRepoName(x), GetRepoName(y), StringComparison.OrdinalIgnoreCase);
            }

            public int GetHashCode(Source obj)
            {
                return StringComparer.OrdinalIgnoreCase.GetHashCode(GetRepoName(obj));
            }
        }

        private static string FormatPathSeparators(string path)
        {
            if (String.IsNullOrEmpty(path))
            {
                return "";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return path.Replace("/", "\\");
            }
            else
            {
                return path.Replace("\\", "/");
            }
        }

        private static void SendCtrlCSignalToProcess(Process process)
        {
            try
            {
                // Prevent concurrent apps from removing the CTRL handler
                lock (_consoleLock)
                {
                    if (process != null && !process.HasExited)
                    {
                        // Prevent the agent process from stopping because of Ctrl + C event with SetConsoleCtrlHandler.
                        // This removes the console CTRL handler.

                        SetConsoleCtrlHandler(null, true);
                        try
                        {
                            // Generate console event for current console with GenerateConsoleCtrlEvent (processGroupId should be zero).
                            // Only the benchmarked apps are attached to the console at this point.
                            GenerateConsoleCtrlEvent(CtrlTypes.CTRL_C_EVENT, 0);

                            // Wait for the process to finish (give it up to 20 seconds)
                            if (process.WaitForExit(20000))
                            {
                                Log.Info("Process has exited");
                            }
                            else
                            {
                                Log.Info("Process did not exit from the CTRL+C");
                            }
                        }
                        finally
                        {
                            // Restore the console CTRL handler of the agent
                            SetConsoleCtrlHandler(null, false);
                        }
                    }
                    else
                    {
                        Log.Info("Skipping signal since process has already exited");
                    }
                }
            }
            catch (Exception exception)
            {
                // InvalidOperationException is thrown when there is no process associated to the process object. 
                // There is no process to kill, Log the exception and shutdown the service. 
                Log.Error(exception);
            }
        }

        public enum ErrorModes : uint
        {
            SYSTEM_DEFAULT = 0x0,
            SEM_FAILCRITICALERRORS = 0x0001,
            SEM_NOALIGNMENTFAULTEXCEPT = 0x0004,
            SEM_NOGPFAULTERRORBOX = 0x0002,
            SEM_NOOPENFILEERRORBOX = 0x8000,
            SEM_NONE = SEM_FAILCRITICALERRORS | SEM_NOALIGNMENTFAULTEXCEPT | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX
        }

        [DllImport("kernel32.dll")]
        static extern ErrorModes SetErrorMode(ErrorModes uMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GenerateConsoleCtrlEvent(CtrlTypes dwCtrlEvent, uint dwProcessGroupId);

        [DllImport("Kernel32", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(HandlerRoutine handler, bool add);

        private delegate bool HandlerRoutine(CtrlTypes CtrlType);

        enum CtrlTypes
        {
            CTRL_C_EVENT = 0,
        }

        /// <param name="providers">
        /// A profile name, or a list of comma separated EventPipe providers to be enabled.
        /// c.f. https://github.com/dotnet/diagnostics/blob/main/documentation/dotnet-trace-instructions.md
        /// </param>
        private static async Task<int> Collect(ManualResetEvent shouldExit, int processId, FileInfo output, int buffersize, bool requestRundown, string providers, TimeSpan duration)
        {
            if (String.IsNullOrWhiteSpace(providers))
            {
                providers = "cpu-sampling";
            }

            var providerArguments = providers.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);

            IEnumerable<EventPipeProvider> providerCollection = new List<EventPipeProvider>();

            foreach (var providerArgument in providerArguments)
            {
                // Is it a profile (cpu-sampling, ...)?
                if (TraceExtensions.DotNETRuntimeProfiles.TryGetValue(providerArgument, out var profile))
                {
                    Log.Info($"Adding dotnet-trace profiles: {providerArgument}");
                    providerCollection = TraceExtensions.Merge(providerCollection, profile);
                }
                else
                {
                    // Is it a CLREvent set (GC+GCHandle)?
                    var clrEvents = TraceExtensions.ToCLREventPipeProviders(providerArgument);
                    if (clrEvents.Any())
                    {
                        Log.Info($"Adding dotnet-trace clrEvents: {providerArgument}");
                        providerCollection = TraceExtensions.Merge(providerCollection, clrEvents);
                    }
                    else
                    {
                        // Is it a known provider (KnownProviderName[:Keywords[:Level][:KeyValueArgs]])?
                        var knownProvider = TraceExtensions.ToProvider(providerArgument);
                        if (knownProvider.Any())
                        {
                            Log.Info($"Adding dotnet-trace provider: {providerArgument}");
                            providerCollection = TraceExtensions.Merge(providerCollection, knownProvider);
                        }
                    }
                }
            }

            if (!providerCollection.Any())
            {
                Log.Info($"Tracing arguments not valid: {providers}");

                return -1;
            }
            else
            {
                Log.Info($"dotnet-trace providers: ");


                foreach (var provider in providerCollection)
                {
                    Log.Info(provider.ToString());
                }
            }

            var failed = false;

            var client = new DiagnosticsClient(processId);
            EventPipeSession traceSession = client.StartEventPipeSession(providerCollection, requestRundown: requestRundown, circularBufferMB: buffersize);

            var collectingTask = new Task(async () =>
            {
                try
                {
                    using (FileStream fs = new FileStream(output.FullName, FileMode.Create, FileAccess.Write))
                    {
                        await traceSession.EventStream.CopyToAsync(fs);
                    }

                    Log.Info($"Tracing session ended.");
                }
                catch (Exception ex)
                {
                    Log.Info($"Tracing failed with exception {ex}");
                    failed = true;
                }
                finally
                {
                    shouldExit.Set();
                }
            });

            collectingTask.Start();

            var durationTask = Task.Delay(duration);

            while (!shouldExit.WaitOne(0) && !durationTask.IsCompleted)
            {
                await Task.Delay(100);
            }

            traceSession.Stop();
            traceSession.Dispose();

            Log.Info($"Tracing finalized");

            return failed ? -1 : 0;
        }

        // ---- dotnet-trace CLI integration (collect / collect-linux modes) ----

        // Lazy installs the pinned dotnet-trace CLI under {_rootTempDir}/dotnet-trace-tools.
        // Idempotent: the `File.Exists` short-circuit makes repeat calls cheap, matching
        // the lock-free pattern used by the SDK install path (EnsureDotnetInstallExistsAsync).
        // Post-install runs `dotnet-trace --version` and throws if the reported version
        // does not contain the pinned constant.
        private static async Task EnsureDotnetTraceCliInstalledAsync()
        {
            if (!string.IsNullOrEmpty(_dotnetTracePath) && File.Exists(_dotnetTracePath))
            {
                return;
            }

            var toolPath = Path.Combine(_rootTempDir ?? Path.GetTempPath(), "dotnet-trace-tools");
            Directory.CreateDirectory(toolPath);

            var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet-trace.exe" : "dotnet-trace";
            var binPath = Path.Combine(toolPath, exeName);

            if (!File.Exists(binPath))
            {
                var dotnetExe = GetDotNetExecutable(_dotnethome);
                Log.Info($"Installing dotnet-trace {DotnetTraceVersion} to {toolPath}");

                // Write a hermetic NuGet.config alongside the tool so the
                // install resolves the dnceng dotnet-tools feed (which is
                // where 10.x previews live) regardless of any global
                // NuGet config the host might have. A bare `--add-source`
                // conflicts with package source mapping when the host has
                // it configured, so we pass a `--configfile` instead.
                var nugetConfigPath = Path.Combine(toolPath, "NuGet.config");
                File.WriteAllText(nugetConfigPath,
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Environment.NewLine +
                    "<configuration>" + Environment.NewLine +
                    "  <packageSources>" + Environment.NewLine +
                    "    <clear />" + Environment.NewLine +
                    "    <add key=\"dotnet-tools\" value=\"" + DotnetToolsFeedUrl + "\" />" + Environment.NewLine +
                    "  </packageSources>" + Environment.NewLine +
                    "</configuration>" + Environment.NewLine);

                var installArgs = $"tool install dotnet-trace --version {DotnetTraceVersion} --tool-path \"{toolPath}\" --configfile \"{nugetConfigPath}\"";
                var result = await ProcessUtil.RunAsync(
                    dotnetExe,
                    installArgs,
                    log: true,
                    throwOnError: false,
                    captureOutput: true,
                    captureError: true);

                if (result.ExitCode != 0 || !File.Exists(binPath))
                {
                    throw new InvalidOperationException(
                        $"`dotnet tool install dotnet-trace --version {DotnetTraceVersion}` failed (exit={result.ExitCode}). stderr: {result.StandardError?.Trim()}");
                }
            }

            var versionResult = await ProcessUtil.RunAsync(
                binPath, "--version",
                log: false,
                throwOnError: false,
                captureOutput: true,
                captureError: true);

            if (versionResult.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"`dotnet-trace --version` failed (exit={versionResult.ExitCode}). stderr: {versionResult.StandardError?.Trim()}");
            }

            var reported = (versionResult.StandardOutput ?? string.Empty).Trim();
            Log.Info($"dotnet-trace installed: {reported}");
            if (!reported.Contains(DotnetTraceVersion, StringComparison.Ordinal))
            {
                // Hard fail: a pinned-version install with a mismatched runtime
                // version is a "we don't know what we have" situation. Usually
                // means the tool-path was pre-populated with a different
                // dotnet-trace by an earlier agent run on a different pin.
                // Reset the cached path so a manual cleanup of `toolPath` lets
                // the next attempt re-run the installer.
                _dotnetTracePath = null;
                throw new InvalidOperationException(
                    $"dotnet-trace reported version '{reported}' does not contain the pinned '{DotnetTraceVersion}'. " +
                    $"Delete '{toolPath}' and retry, or update DotnetTraceVersion to match.");
            }

            _dotnetTracePath = binPath;
        }

        // Static prereq check for `DotNetTraceCollectMode=collect-linux`.
        // Returns (true, null) on success, or (false, <verbatim error text>) on failure.
        // The error text is contractual — see plan §"Container caveat for collect-linux
        // prerequisites" for the verbatim form. **Callers must hard-fail the job on
        // failure rather than silently substituting `collect` mode.**
        internal static (bool ok, string error) ValidateCollectLinuxPrerequisites()
        {
            var osDesc = RuntimeInformation.OSDescription;
            string kernelRaw = "unknown";
            string euidText = "unknown";

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return (false, BuildCollectLinuxPrereqError(osDesc, euidText, kernelRaw));
            }

            uint euid;
            try
            {
                euid = Mono.Unix.Native.Syscall.geteuid();
                euidText = euid.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                return (false, $"DotNetTraceCollectMode=collect-linux failed to read effective UID: {ex.Message}");
            }

            Version kernelVersion = null;
            try
            {
                kernelRaw = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
                kernelVersion = ParseKernelVersion(kernelRaw);
            }
            catch (Exception ex)
            {
                Log.Warning($"Could not read /proc/sys/kernel/osrelease: {ex.Message}");
            }

            if (euid != 0)
            {
                return (false, BuildCollectLinuxPrereqError(osDesc, euidText, kernelRaw));
            }

            if (kernelVersion == null || kernelVersion < new Version(6, 4))
            {
                return (false, BuildCollectLinuxPrereqError(osDesc, euidText, kernelRaw));
            }

            return (true, null);
        }

        private static string BuildCollectLinuxPrereqError(string os, string euid, string kernel)
        {
            return $"DotNetTraceCollectMode=collect-linux requires Linux, root (effective UID 0), and kernel >= 6.4. Detected: OS={os}, EUID={euid}, kernel={kernel}. Set DotNetTraceCollectMode=collect to use EventPipe collection instead.";
        }

        // Anchored at the start so it captures the leading major.minor[.patch]
        // numeric version and naturally ignores any build/suffix text and
        // whatever delimiter introduces it (e.g. "6.8.0-1018-azure", "6.4.0-rc1",
        // "5.15.0+"). This makes enumerating individual delimiters unnecessary.
        private static readonly Regex _kernelVersionRegex =
            new(@"^(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.Compiled);

        // Parses a Linux kernel release string like "6.8.0-1018-azure" → 6.8.0
        // Returns null on unparseable input.
        internal static Version ParseKernelVersion(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var match = _kernelVersionRegex.Match(raw.Trim());
            if (!match.Success)
            {
                return null;
            }

            var major = int.Parse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
            var minor = int.Parse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture);
            var patch = match.Groups[3].Success
                ? int.Parse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture)
                : 0;

            return new Version(major, minor, patch);
        }

        // Legacy CLR-keyword aliases that crank rewrites on the way to the CLI.
        // The modern dotnet-trace's ProviderUtils actually still accepts the typos and
        // the pre-2024 names, so these rewrites are mostly cosmetic — they normalize
        // user configs to the modern vocabulary for log readability and to give users
        // a one-time nudge that their config is using legacy names.
        private static readonly Dictionary<string, string> _legacyKeywordAliases =
            new(StringComparer.OrdinalIgnoreCase)
            {
                { "gcsampledobjectallcationhigh", "gcsampledobjectallocationhigh" },
                { "gcsampledobjectallcationlow",  "gcsampledobjectallocationlow"  },
                { "fusion",                       "assemblyloader"                },
                { "gcheapcollect",                "managedheapcollect"            },
            };

        // Rewrites legacy CLR keyword aliases inside a (possibly-`+`-joined)
        // keyword expression. Returns the rewritten expression and a list of
        // "before→after" notes when something changed (null when nothing did).
        // Returns the input unchanged if it looks like a provider spec (`Name:Keywords:Level`).
        internal static string NormalizeClrEventExpression(string expression, out List<string> notes)
        {
            notes = null;
            if (string.IsNullOrEmpty(expression) || expression.Contains(':'))
            {
                return expression;
            }

            if (!expression.Contains('+'))
            {
                if (_legacyKeywordAliases.TryGetValue(expression, out var modernSingle))
                {
                    notes = new List<string> { $"{expression}\u2192{modernSingle}" };
                    return modernSingle;
                }
                return expression;
            }

            var parts = expression.Split('+', StringSplitOptions.RemoveEmptyEntries);
            var rewritten = new string[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim();
                if (_legacyKeywordAliases.TryGetValue(p, out var modern))
                {
                    rewritten[i] = modern;
                    (notes ??= new List<string>()).Add($"{p}\u2192{modern}");
                }
                else
                {
                    rewritten[i] = p;
                }
            }
            return string.Join("+", rewritten);
        }

        // Builds the argv to spawn `dotnet-trace <verb> ...` and the list of
        // rewrite notes describing any legacy aliases that were normalized.
        // `internal` so the unit tests can validate the classifier without
        // touching the wire.
        internal static (List<string> argv, List<string> rewriteNotes) BuildDotnetTraceCliArgs(
            Job job, string verb, FileInfo output)
        {
            var argv = new List<string> { verb };
            var rewrites = new List<string>();

            argv.Add("-p");
            argv.Add(job.ActiveProcessId.ToString(CultureInfo.InvariantCulture));

            argv.Add("-o");
            argv.Add(output.FullName);

            // --buffersize is a `collect`-only flag. collect-linux uses perf_event
            // ring buffers and rejects unknown tokens (TreatUnmatchedTokensAsErrors=true).
            if (string.Equals(verb, "collect", StringComparison.OrdinalIgnoreCase) &&
                job.DotNetTraceBufferSizeMB > 0 &&
                job.DotNetTraceBufferSizeMB != 256)
            {
                argv.Add("--buffersize");
                argv.Add(job.DotNetTraceBufferSizeMB.ToString(CultureInfo.InvariantCulture));
            }

            var tokens = (job.DotNetTraceProviders ?? string.Empty)
                .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => !string.IsNullOrEmpty(t))
                .ToList();

            var profiles = new List<string>();
            var clrEventParts = new List<string>();
            var providerSpecs = new List<string>();

            void AddClassified(string token)
            {
                if (string.IsNullOrEmpty(token)) return;
                if (token.Contains(':'))
                {
                    providerSpecs.Add(token);
                    return;
                }
                if (TraceExtensions.DotNETRuntimeProfiles.ContainsKey(token))
                {
                    profiles.Add(token);
                    return;
                }
                // CLR keyword expression -- single keyword or `+`-joined list.
                // Only classify as --clrevents if EVERY part is a known CLR
                // keyword; the dotnet-trace CLI rejects unknown keywords on
                // --clrevents (TreatUnmatchedTokensAsErrors=true). Otherwise
                // fall through to --providers, which accepts bare provider
                // names such as `Microsoft-DotNETCore-SampleProfiler`.
                if (TraceExtensions.IsRecognizedClrKeywordExpression(token))
                {
                    foreach (var p in token.Split('+', StringSplitOptions.RemoveEmptyEntries))
                    {
                        clrEventParts.Add(p);
                    }
                    return;
                }
                providerSpecs.Add(token);
            }

            if (tokens.Count == 0)
            {
                // CLI-mode defaults differ from the in-process default of
                // "cpu-sampling" because in modern dotnet-trace `cpu-sampling`
                // is a collect-linux-exclusive profile (kernel CPU sampling).
                // For `collect`, fall back to the upstream-recommended pair.
                if (string.Equals(verb, "collect-linux", StringComparison.OrdinalIgnoreCase))
                {
                    profiles.Add("cpu-sampling");
                }
                else
                {
                    profiles.Add("dotnet-sampled-thread-time");
                    profiles.Add("dotnet-common");
                }
            }
            else
            {
                foreach (var raw in tokens)
                {
                    // Rewrite #1 (REQUIRED): cpu-sampling in `collect` mode → dotnet-sampled-thread-time.
                    // cpu-sampling is collect-linux-exclusive in modern dotnet-trace; passing
                    // it to `collect` would be rejected by the CLI.
                    if (string.Equals(verb, "collect", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(raw, "cpu-sampling", StringComparison.OrdinalIgnoreCase))
                    {
                        rewrites.Add("cpu-sampling\u2192dotnet-sampled-thread-time");
                        AddClassified("dotnet-sampled-thread-time");
                        continue;
                    }

                    // Rewrite #2 (COSMETIC): typo'd / pre-2024 CLR keyword aliases.
                    var rewritten = NormalizeClrEventExpression(raw, out var noted);
                    if (noted != null)
                    {
                        rewrites.AddRange(noted);
                    }
                    AddClassified(rewritten);
                }
            }

            if (profiles.Count > 0)
            {
                argv.Add("--profile");
                argv.Add(string.Join(",", profiles.Distinct(StringComparer.OrdinalIgnoreCase)));
            }
            if (providerSpecs.Count > 0)
            {
                argv.Add("--providers");
                argv.Add(string.Join(",", providerSpecs));
            }
            if (clrEventParts.Count > 0)
            {
                argv.Add("--clrevents");
                argv.Add(string.Join("+", clrEventParts.Distinct(StringComparer.OrdinalIgnoreCase)));
            }

            return (argv, rewrites);
        }

        // Runs `dotnet-trace <verb> ...` as a child process. Waits for the
        // benchmark to signal `shouldExit`, then sends SIGINT and waits up
        // to a per-mode grace period for the CLI to finalize the trace.
        // Captures stderr verbatim into `job.Error` on failure paths so that
        // collect-linux kernel/capability failures surface to the user.
        private static async Task<int> CollectViaDotNetTraceCliAsync(
            Job job, ManualResetEvent shouldExit, string verb, FileInfo output)
        {
            try
            {
                await EnsureDotnetTraceCliInstalledAsync();
            }
            catch (Exception ex)
            {
                var msg = $"Failed to install dotnet-trace CLI: {ex.Message}";
                Log.Error(ex, msg);
                job.Error = string.IsNullOrEmpty(job.Error) ? msg : (job.Error + Environment.NewLine + msg);
                shouldExit.Set();
                return -1;
            }

            var (argv, rewrites) = BuildDotnetTraceCliArgs(job, verb, output);

            if (rewrites.Count > 0)
            {
                Log.Info($"dotnet-trace providers normalized: {string.Join(", ", rewrites)}");
            }

            Log.Info($"Starting dotnet-trace: {_dotnetTracePath} {string.Join(" ", argv)}");

            var psi = new ProcessStartInfo
            {
                FileName = _dotnetTracePath,
                WorkingDirectory = job.BasePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Redirect stdin so dotnet-trace's `Console.IsInputRedirected`
                // returns true. The CLI's progress LineRewriter probes the
                // console capabilities (ANSI cursor positioning) when stdin
                // looks interactive, which fails noisily in a non-TTY child
                // (Console.CursorTop is -1, SetCursorPosition throws). The
                // 10.x+ tool also guards LineToClear >= 0 explicitly; this
                // belt-and-suspenders keeps us safe if the pin moves forward
                // to a tool build without that guard. We never write to stdin
                // -- stop is signaled with SIGINT on Linux.
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in argv)
            {
                psi.ArgumentList.Add(a);
            }

            var stderrBuilder = new StringBuilder();
            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };

            proc.OutputDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e?.Data)) Log.Info($"[dotnet-trace] {e.Data}");
            };
            proc.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e?.Data))
                {
                    Log.Info($"[dotnet-trace stderr] {e.Data}");
                    lock (stderrBuilder)
                    {
                        stderrBuilder.AppendLine(e.Data);
                    }
                }
            };

            try
            {
                proc.Start();
            }
            catch (Exception ex)
            {
                var msg = $"Failed to start dotnet-trace process: {ex.Message}";
                Log.Error(ex, msg);
                job.Error = string.IsNullOrEmpty(job.Error) ? msg : (job.Error + Environment.NewLine + msg);
                shouldExit.Set();
                return -1;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // Wait for either the benchmark to signal stop, or for the CLI to die early.
            while (!shouldExit.WaitOne(0))
            {
                if (proc.HasExited)
                {
                    string capturedErr;
                    lock (stderrBuilder) { capturedErr = stderrBuilder.ToString().Trim(); }
                    var msg = $"dotnet-trace exited unexpectedly with code {proc.ExitCode} before the benchmark completed.";
                    if (!string.IsNullOrEmpty(capturedErr)) msg += $" stderr: {capturedErr}";
                    Log.Warning(msg);
                    job.Error = string.IsNullOrEmpty(job.Error) ? msg : (job.Error + Environment.NewLine + msg);
                    shouldExit.Set();
                    return proc.ExitCode == 0 ? -1 : proc.ExitCode;
                }
                await Task.Delay(200);
            }

            // Benchmark signaled stop. Send SIGINT for a graceful flush+rundown.
            Log.Info("Stopping dotnet-trace CLI (sending SIGINT)");
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    Mono.Unix.Native.Syscall.kill(proc.Id, Mono.Unix.Native.Signum.SIGINT);
                }
                else
                {
                    // On Windows, dotnet-trace's stop handshake over a console
                    // signal is unreliable for non-console child processes. The
                    // grace-period loop below will fall through to Kill().
                    try { proc.CloseMainWindow(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Failed to signal dotnet-trace to stop: {ex.Message}");
            }

            var graceSec = job.DotNetTraceStopTimeoutSec > 0
                ? job.DotNetTraceStopTimeoutSec
                : (string.Equals(verb, "collect-linux", StringComparison.OrdinalIgnoreCase) ? 180 : 60);

            var deadline = DateTime.UtcNow.AddSeconds(graceSec);
            while (!proc.HasExited && DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
            }

            if (!proc.HasExited)
            {
                Log.Warning($"dotnet-trace did not finalize within {graceSec}s; trace may be incomplete");
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await proc.WaitForExitAsync(); } catch { }
            }

            Log.Info($"dotnet-trace exited with code {proc.ExitCode}");

            output.Refresh();
            if (output.Exists && output.Length > 0)
            {
                Log.Info($"dotnet-trace produced trace at {output.FullName} ({output.Length} bytes)");
                return 0;
            }

            string finalErr;
            lock (stderrBuilder) { finalErr = stderrBuilder.ToString().Trim(); }
            var failMsg = $"dotnet-trace produced no usable trace. exit code={proc.ExitCode}.";
            if (!string.IsNullOrEmpty(finalErr)) failMsg += $" stderr: {finalErr}";
            Log.Warning(failMsg);
            job.Error = string.IsNullOrEmpty(job.Error) ? failMsg : (job.Error + Environment.NewLine + failMsg);
            return -1;
        }

        public static void CreateTemporaryFolders()
        {
            if (String.IsNullOrEmpty(_rootTempDir))
            {
                // From the /tmp folder (in Docker, should be mounted to /mnt/benchmarks) use a specific 'benchmarksserver' root folder to isolate from other services
                // that use the temp folder, and create a sub-folder (process-id) for each server running.
                // The cron job is responsible for cleaning the folders
                _rootTempDir = Path.Combine(_buildPath, $"benchmarks-server-{Environment.ProcessId}");

                if (Directory.Exists(_rootTempDir))
                {
                    Directory.Delete(_rootTempDir, true);
                }
            }

            Directory.CreateDirectory(_rootTempDir);

            if (String.IsNullOrEmpty(_dotnethome))
            {
                _dotnethome = GetTempDir();
            }
        }

        public static async Task EnsureDotnetInstallExistsAsync()
        {
            Log.Info($"Checking requirements...");

            // Add a NuGet.config for the self-contained deployments to be able to find the runtime packages on the CI feeds
            // This is not taken into account however if the source folder contains its own with a <clear /> statement as this one
            // is defined in the root benchmarks agent folder.

            var rootNugetConfig = Path.Combine(_rootTempDir, "NuGet.config");

            if (!File.Exists(rootNugetConfig))
            {
                CreateNuGetConfig(includeCrankSources: true).Save(rootNugetConfig);
            }

            // Download PerfView and Ultra on Windows
            if (OperatingSystem == OperatingSystem.Windows)
            {
                if (String.IsNullOrEmpty(_perfviewPath))
                {
                    _perfviewPath = Path.Combine(Path.GetTempPath(), PerfViewVersion, Path.GetFileName(_perfviewUrl));
                }

                // Ensure the folder already exists
                Directory.CreateDirectory(Path.GetDirectoryName(_perfviewPath));

                if (!File.Exists(_perfviewPath))
                {
                    Log.Info($"Downloading PerfView to '{_perfviewPath}'");
                    if (!await DownloadFileAsync(_perfviewUrl, _perfviewPath, maxRetries: 5, timeout: 60, throwOnError: false))
                    {
                        Log.Warning("Failed to download PerfView.exe");
                    }
                }

                if (String.IsNullOrEmpty(_ultraPath))
                {
                    var archivePath = Path.Combine(_rootTempDir, "ultra", UltraVersion, "ultra.zip");
                    Directory.CreateDirectory(Path.GetDirectoryName(archivePath));

                    bool ultraDownloaded = true;
                    if (!File.Exists(archivePath))
                    {
                        ultraDownloaded = await DownloadFileAsync(_ultraUrl, archivePath, maxRetries: 5, timeout: 60, throwOnError: false);
                        if (!ultraDownloaded)
                        {
                            Log.Warning("Failed to download Ultra from NuGet");
                        }
                    }

                    if (ultraDownloaded)
                    {
                        var ultraFilesPath = Path.Combine(_rootTempDir, "ultra", UltraVersion);
                        ZipFile.ExtractToDirectory(archivePath, ultraFilesPath);

                        _ultraPath = Path.Combine(ultraFilesPath, "tools", "net8.0", "any", "ultra.dll");
                        Log.Info($"Ultra available at '{_ultraPath}'");
                    }
                    else
                    {
                        Log.Warning($"Failed to download ultra via {_ultraUrl}. It will not be available.");
                    }
                }
            }

            if (String.IsNullOrEmpty(_dotnetInstallPath))
            {
                // Download dotnet-install at startup, once.
                _dotnetInstallPath = Path.Combine(_rootTempDir, Path.GetRandomFileName());
            }

            // Ensure the folder already exists
            Directory.CreateDirectory(_dotnetInstallPath);

            var _dotnetInstallUrl = OperatingSystem == OperatingSystem.Windows
                ? _dotnetInstallPs1Url
                : _dotnetInstallShUrl
                ;

            var dotnetInstallFilename = Path.Combine(_dotnetInstallPath, Path.GetFileName(_dotnetInstallUrl));

            if (!File.Exists(dotnetInstallFilename))
            {
                Log.Info($"Downloading dotnet-install to '{dotnetInstallFilename}'");
                await DownloadFileAsync(_dotnetInstallUrl, dotnetInstallFilename, maxRetries: 5, timeout: 60);
            }
        }

        private void OnShutdown()
        {
            try
            {
                Log.Info("Cancelling remaining jobs");

                if (!_processJobsCts.IsCancellationRequested)
                {
                    _processJobsCts.Cancel();

                    Task.WaitAny(_processJobsTask, Task.Delay(TimeSpan.FromSeconds(30)));
                }

                Log.Info("Cleaning up temporary folder...");

                // build servers will hold locks on dotnet.exe otherwise
                // c.f. https://github.com/dotnet/sdk/issues/9487

                // If dotnet hasn't yet been installed, don't try to shutdown the build servers
                if (File.Exists(GetDotNetExecutable(_dotnethome)))
                {
                    ProcessUtil.RunAsync(
                        GetDotNetExecutable(_dotnethome),
                        "build-server shutdown",
                        workingDirectory: _dotnethome,
                        timeout: TimeSpan.FromSeconds(20),
                        log: true).GetAwaiter().GetResult();
                }

                if (_cleanup && Directory.Exists(_rootTempDir))
                {
                    TryDeleteDirAsync(_rootTempDir).GetAwaiter().GetResult();
                }
            }
            finally
            {
            }
        }

        private static KeyValuePair<double, double>[] ParseQuantiles(string quantileList)
        {
            var quantileParts = quantileList.Split(';', StringSplitOptions.RemoveEmptyEntries);
            var quantiles = new List<KeyValuePair<double, double>>();
            foreach (var quantile in quantileParts)
            {
                var keyValParts = quantile.Split('=', StringSplitOptions.RemoveEmptyEntries);
                if (keyValParts.Length != 2)
                {
                    continue;
                }
                if (!double.TryParse(keyValParts[0], NumberStyles.Number | NumberStyles.Float, CultureInfo.InvariantCulture, out var key))
                {
                    continue;
                }
                if (!double.TryParse(keyValParts[1], NumberStyles.Number | NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                {
                    continue;
                }
                quantiles.Add(new KeyValuePair<double, double>(key, val));
            }
            return quantiles.ToArray();
        }

        /// <summary>
        /// Returns the version prefix. For instance, 9.0.0-rtm will return "9.0", net10.0 will return 10.0
        /// </summary>
        private static string ExtractVersionPrefix(string version)
        {
            if (version.StartsWith("net"))
            {
                version = version[3..];
            }

            return version[..(version.IndexOf('.') + 2)];
        }
    }
}
