// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Microsoft.Crank.Models
{
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public class Job
    {
        public const string DefaultProfileType = "dotnet-trace";
        public const string DotnetTraceProfileType = "dotnet-trace";
        public const string UltraProfileType = "ultra";
        public const string PerfViewProfileType = "perfview";

        public int DriverVersion { get; set; } = 0;

        // 1: Introduced Initializing state
        // 2: Introduced Measurements/Metadata
        // 3: Output value not serialized
        // 4: Simplified rest endpoints
        // 5: Support for gzipped uploads

        public int ServerVersion { get; set; } = 5;

        public int Id { get; set; }

        /// <summary>
        /// Common identifier for all jobs in a scenario.
        /// Multiple jobs with the same RunId can be started on the same agent
        /// </summary>
        public string RunId { get; set; } = Guid.NewGuid().ToString("n");

        public string CrankArguments { get; set; }
        public string Origin { get; set; }

        public string Hardware { get; set; }

        public string HardwareVersion { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public OperatingSystem? OperatingSystem { get; set; }

        public string Service { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public Scheme Scheme { get; set; }
        public int Port { get; set; } = 5000;
        public string Path { get; set; } = "/";

        // The client connections. Allows a json document to define this value for the client.
        public int Connections { get; set; }

        // The client threads. Allows a json document to define this value for the client.
        public int Threads { get; set; }

        public string ReadyStateText { get; set; }

        // A console application doesn't expose and endpoint that can be used to detect it is ready
        public bool IsConsoleApp { get; set; }
        public string AspNetCoreVersion { get; set; } = "";
        public string RuntimeVersion { get; set; } = "";
        public string DesktopVersion { get; set; } = "";
        public string SdkVersion { get; set; } = "";
        public string UseMonoRuntime { get; set; } = "";
        public bool NoGlobalJson { get; set; }

        // Build Cache Service note: on the "ci" channel BOTH the base runtime (Microsoft.NETCore.App, from
        // dotnet/runtime) and the ASP.NET Core shared framework (Microsoft.AspNetCore.App, from
        // dotnet/aspnetcore) are overridden from BCS. Each repo's build is selected via the existing
        // RuntimeVersion / AspNetCoreVersion arguments, which on this channel carry a commit SHA
        // (empty = the latest build on main). The "latest" lookup always targets main, since the pipeline
        // only builds main. RID/config is auto-derived from the agent platform per repo.

        // Delay from the process started to the console receiving "Application started"
        public TimeSpan StartupMainMethod { get; set; }
        public TimeSpan BuildTime { get; set; }
        public long PublishedSize { get; set; }

        [Obsolete("Source should be stored in Sources dictionary instead")]
        [JsonPropertyOrder(999)]
        [JsonObjectCreationHandling(JsonObjectCreationHandling.Replace)]
        // Getter and Setter is implemented for backwards compatibility with older configs and agents
        public Source Source
        {
            get
            {
                if (Sources.Count == 1)
                {
                    var sourceEntry = Sources.Single();
                    var source = sourceEntry.Value;

                    // Only create a Source object if directly convertible.
                    if (sourceEntry.Key.Equals(Source.DefaultSource) && string.Empty.Equals(source.DestinationFolder))
                    {
                        return new Source
                        {
                            BranchOrCommit = source.BranchOrCommit,
                            CacheOnAgent = source.CacheOnAgent,
                            DestinationFolder = source.DestinationFolder,
                            DockerCommand = DockerCommand,
                            DockerContextDirectory = DockerContextDirectory,
                            DockerFetchPath = DockerFetchPath,
                            DockerFile = DockerFile,
                            DockerImageName = DockerImageName,
                            DockerLoad = DockerLoad,
                            DockerPull = DockerPull,
                            InitSubmodules = source.InitSubmodules,
                            LocalFolder = source.LocalFolder,
                            NoBuild = NoBuild,
                            Project = Project,
                            Repository = source.Repository,
                            SourceKey = source.SourceKey,
                            SourceCode = source.SourceCode
                        };
                    }
                }
                return null;
            }
            set
            {
                if (value == null)
                {
                    return;
                }

                // Since source was intended to be cloned to the root of the working directory, set the destination to empty
                value.DestinationFolder = "";
                Sources.Clear();
                Sources.Add(Source.DefaultSource, value);
                Project = value.Project;
                DockerFile = value.DockerFile;
                DockerPull = value.DockerPull;
                DockerImageName = value.DockerImageName;
                DockerCommand = value.DockerCommand;
                DockerLoad = value.DockerLoad;
                DockerContextDirectory = value.DockerContextDirectory;
                DockerFetchPath = value.DockerFetchPath;
                NoBuild = value.NoBuild;
            }
        }

        /// <summary>
        /// The source information for the benchmarked application
        /// </summary>
        public Dictionary<string, Source> Sources { get; } = [];
        public string BuildKey { get; set; }
        public string Project { get; set; }
        public string DockerFile { get; set; }
        public string DockerPull { get; set; }
        public string DockerImageName { get; set; }
        public string DockerCommand { get; set; } // Optional command arguments for 'docker run'
        public string DockerLoad { get; set; } // Relative to the docker folder
        public string DockerContextDirectory { get; set; }
        public string DockerFetchPath { get; set; }

        /// <summary>
        /// When SourceKey is defined, indicates whether a build should still occur. 
        /// </summary>
        public bool NoBuild { get; set; }
        public string Executable { get; set; }
        public string Arguments { get; set; }
        public bool NoArguments { get; set; } = true;

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public JobState State { get; set; }

        public int? ExitCode { get; set; }

        public string Url { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public WebHost WebHost { get; set; } = WebHost.KestrelSockets;

        public bool UseRuntimeStore { get; set; }

        public List<Attachment> Attachments { get; } = [];
        public List<Attachment> BuildAttachments { get; } = [];
        public DateTime CreationUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastDriverCommunicationUtc { get; set; } = DateTime.UtcNow;

        // Profile options
        public bool Profile { get; set; }
        public string ProfileType { get; set; } = DefaultProfileType;
        public string ProfileArguments { get; set; } = "";

        // dotnet-trace options
        public bool DotNetTrace { get; set; }
        public string DotNetTraceProviders { get; set; }

        // Size (in MB) of the EventPipe circular buffer used by dotnet-trace collection.
        // Default of 256 preserves the legacy hardcoded value.
        public int DotNetTraceBufferSizeMB { get; set; } = 256;

        // Whether to request a rundown phase at the end of the EventPipe session.
        // Default of true preserves the legacy implicit overload behavior.
        public bool DotNetTraceRequestRundown { get; set; } = true;

        // Selects how dotnet-trace captures the trace:
        //   "default"      - in-process EventPipe via DiagnosticsClient (today's behavior).
        //   "collect"      - shells out to the dotnet-trace CLI's `collect` verb.
        //   "collect-linux"- shells out to the dotnet-trace CLI's `collect-linux` verb,
        //                    which uses perf_event_open to capture kernel + native frames
        //                    machine-wide. Linux-only, requires root and kernel >= 6.4.
        // Default of "default" preserves the legacy in-process behavior so that
        // mixed-version controller/agent combinations stay byte-for-byte equivalent.
        public string DotNetTraceCollectMode { get; set; } = "default";

        // Grace period (seconds) to wait for `dotnet-trace` to finalize a trace after
        // SIGINT before considering the trace possibly incomplete. Only used by the
        // CLI collect modes (`collect`, `collect-linux`). A value of 0 selects the
        // per-mode default (60s for collect, 180s for collect-linux). Timeout logs
        // [WRN] and keeps the partial trace but does not fail the job.
        public int DotNetTraceStopTimeoutSec { get; set; } = 0;

        // Dump
        public bool DumpProcess { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DumpTypeOption DumpType { get; set; } = DumpTypeOption.Mini;
        public string DumpFile { get; set; }

        // Perfview/Perfcollect
        public bool Collect { get; set; }
        public string CollectArguments { get; set; }
        public bool CollectSwapMemory { get; set; }
        public string PerfViewTraceFile { get; set; }

        // Other collection options

        /// <summary>
        /// Whether to collect the startup phase or not.
        /// If <c>false</c> (default) the collection is triggered when the ready state is detected.
        /// </summary>
        public bool CollectStartup { get; set; }

        // For backward compatibility. Use Options.CollectCounters instead
        public bool CollectCounters { get; set; }

        /// <summary>
        /// The expected interval for each recurring measurements (dotnet counters, custom measurements, ...)
        /// </summary>
        public int MeasurementsIntervalSec { get; set; } = 1;

        /// <summary>
        /// The list of performance counter providers to be collected.
        /// </summary>
        public List<DotnetCounter> Counters { get; } = [];
        public string BasePath { get; set; }
        public int ProcessId { get; set; }
        public int ChildProcessId { get; set; }
        public int ActiveProcessId => ChildProcessId > 0 ? ChildProcessId : ProcessId;
        public int[] AllProcessIds => ChildProcessId > 0 ? [ChildProcessId, ProcessId] : [ProcessId];
        public Dictionary<string, string> EnvironmentVariables { get; } = [];
        public Dictionary<string, string> PackageReferences { get; } = [];
        public List<string> BuildArguments { get; } = [];
        public bool NoClean { get; set; }
        public string Framework { get; set; }
        public string Channel { get; set; }
        public string Error { get; set; }
        [JsonIgnore]
        public RollingLog Output { get; set; } = new RollingLog(10000);
        public bool SelfContained { get; set; }
        public string BeforeScript { get; set; }
        /// <summary>
        /// A script executed very early in the job lifecycle, after sources are retrieved and the working directory is known,
        /// but before any Docker build/pull/load or .NET restore/build steps. Can be used to perform authentication (e.g. docker login),
        /// prepare private feeds, mutate source, etc.
        /// </summary>
        public string InitScript { get; set; }
        public string AfterScript { get; set; }
        public string StoppingScript { get; set; }
        public ulong MemoryLimitInBytes { get; set; }
        public double CpuLimitRatio { get; set; }
        public string CpuSet { get; set; } // e.g., 0 or 0-3 or 1-4,6
        public ConcurrentQueue<Measurement> Measurements { get; set; } = new ConcurrentQueue<Measurement>();
        public ConcurrentQueue<MeasurementMetadata> Metadata { get; set; } = new ConcurrentQueue<MeasurementMetadata>();

        [JsonIgnore]
        public int TrackedProcessId => Math.Max(ChildProcessId, ProcessId);

        /// <summary>
        /// The build log. This property is kept on the server side.
        /// </summary>
        [JsonIgnore]
        public RollingLog BuildLog { get; set; } = new RollingLog(10000);

        // These properties are used to map custom arguments to the scenario files

        [JsonIgnore]
        public string[] OutputFilesArgument { get; set; } = Array.Empty<string>();

        [JsonInclude]
        [JsonPropertyName("OutputFiles")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        private string[] OutputFilesArgumentSetter
        {
            get => null;
            set => OutputFilesArgument = value;
        }

        [JsonIgnore]
        public string[] OutputArchivesArgument { get; set; } = Array.Empty<string>();

        [JsonInclude]
        [JsonPropertyName("OutputArchives")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        private string[] OutputArchivesArgumentSetter
        {
            get => null;
            set => OutputArchivesArgument = value;
        }

        [JsonIgnore]
        public string[] BuildFilesArgument { get; set; } = Array.Empty<string>();

        [JsonInclude]
        [JsonPropertyName("BuildFiles")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        private string[] BuildFilesArgumentSetter
        {
            get => null;
            set => BuildFilesArgument = value;
        }

        [JsonIgnore]
        public string[] BuildArchivesArgument { get; set; } = Array.Empty<string>();

        [JsonInclude]
        [JsonPropertyName("BuildArchives")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        private string[] BuildArchivesArgumentSetter
        {
            get => null;
            set => BuildArchivesArgument = value;
        }

        public List<string> Endpoints { get; } = [];

        public JsonObject Variables { get; set; }

        public bool WaitForExit { get; set; }
        /// <summary>
        /// Gets or sets the maximum time in seconds the job should be allowed to run.
        /// After that time the controller will stop the job.
        /// When set to 0, the controller never stops the job.
        /// </summary>
        public int Timeout { get; set; } = 0;

        // Custom StartTimeout for the server job
        public TimeSpan StartTimeout { get; set; } = TimeSpan.Zero;

        // Custom CollectTimeout for the server job
        public TimeSpan CollectTimeout { get; set; } = TimeSpan.Zero;

        // Custom build timeout
        public TimeSpan BuildTimeout { get; set; } = TimeSpan.Zero;

        public Options Options { get; set; } = new Options();

        public List<string> Features { get; } = [];

        /// Script that is executed once the templates have been processed.
        public List<string> OnConfigure { get; } = [];

        public List<Dependency> Dependencies { get; } = [];

        public bool CollectDependencies { get; set; }

        /// <summary>
        /// Names of additional processes to track.
        /// </summary>
        public List<string> AdditionalProcesses { get; set; } = [];

        /// <summary>
        /// Whether to patch the TFM of project references.
        /// </summary>
        public bool PatchReferences { get; set; } = false;

        public Dictionary<string, List<CommandDefinition>> Commands { get; set; }

        public List<string> BeforeJob { get; } = [];

        public List<string> AfterJob { get; } = [];

        public EnvironmentData Environment { get; set; } = new EnvironmentData();

        public bool IsDocker()
        {
            return !String.IsNullOrEmpty(DockerFile) || !String.IsNullOrEmpty(DockerImageName) || !String.IsNullOrEmpty(DockerPull);
        }

        public string GetNormalizedImageName()
        {
            if (!string.IsNullOrEmpty(DockerPull))
            {
                return DockerPull.ToLowerInvariant();
            }

            // If DockerLoad option is used, the image must be set to the one used to build it
            if (!string.IsNullOrEmpty(DockerLoad))
            {
                return DockerImageName;
            }

            if (!string.IsNullOrEmpty(DockerImageName))
            {
                // If the docker image name already starts with benchmarks, reuse it
                // This prefix is used to clean any dangling container that would not have been stopped automatically
                if (DockerImageName.StartsWith("benchmarks_"))
                {
                    return DockerImageName;
                }
                else
                {
                    return $"benchmarks_{DockerImageName}".ToLowerInvariant();
                }
            }
            else
            {
                return $"benchmarks_{System.IO.Path.GetFileNameWithoutExtension(DockerFile)}".ToLowerInvariant();
            }
        }

        public BuildKeyData GetBuildKeyData()
        {
            return new BuildKeyData
            {
                Sources = Sources.ToDictionary(s => s.Key, s => (s.Value.DestinationFolder, s.Value.GetSourceKeyData())),
                Project = Project,
                RuntimeVersion = RuntimeVersion,
                DesktopVersion = DesktopVersion,
                AspNetCoreVersion = AspNetCoreVersion,
                SdkVersion = SdkVersion,
                Framework = Framework,
                Channel = Channel,
                PatchReferences = PatchReferences,
                PackageReferences = PackageReferences,
                NoGlobalJson = NoGlobalJson,
                UseRuntimeStore = UseRuntimeStore,
                BuildArguments = BuildArguments,
                SelfContained = SelfContained,
                Executable = Executable,
                Collect = Collect,
                UseMonoRuntime = UseMonoRuntime,
                BuildFiles = Options.BuildFiles,
                BuildArchives = Options.BuildArchives,
                OutputFiles = Options.OutputFiles,
                OutputArchives = Options.OutputArchives,
                CollectDependencies = CollectDependencies,
                DockerLoad = DockerLoad,
                DockerPull = DockerPull,
                DockerFile = DockerFile,
                DockerImageName = DockerImageName,
                DockerContextDirectory = DockerContextDirectory,
            };
        }

        public List<int> CalculateCpuList()
        {
            if (string.IsNullOrWhiteSpace(CpuSet))
            {
                return new();
            }

            var result = new List<int>();

            var ranges = CpuSet.Split(',', StringSplitOptions.RemoveEmptyEntries);
            foreach (var r in ranges)
            {
                var bounds = r.Split('-', 2);

                if (bounds.Length == 1)
                {
                    result.Add(int.Parse(bounds[0]));
                }
                else
                {
                    for (var i = int.Parse(bounds[0]); i <= int.Parse(bounds[1]); i++)
                    {
                        result.Add(i);
                    }
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Represents a set of properties that configure some behaviors on the driver.
    /// These options are not sent to the server.
    /// </summary>
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public class Options
    {
        public bool DisplayOutput { get; set; }
        public bool DownloadOutput { get; set; }
        public string DownloadOutputOutput { get; set; }
        public bool DownloadBuildLog { get; set; }
        public string DownloadBuildLogOutput { get; set; }
        public bool Fetch { get; set; }
        public string FetchOutput { get; set; }
        public List<string> DownloadFiles { get; } = [];
        public string DownloadFilesOutput { get; set; }
        public string TraceOutput { get; set; }
        public bool DisplayBuild { get; set; }
        public string RequiredOperatingSystem { get; set; }
        public string RequiredArchitecture { get; set; }
        public bool DiscardResults { get; set; }
        public List<string> BuildFiles { get; } = [];
        public List<string> OutputFiles { get; } = [];
        public List<string> BuildArchives { get; } = [];
        public List<string> OutputArchives { get; } = [];
        public bool BenchmarkDotNet { get; set; }
        public bool? CollectCounters { get; set; }
        public List<string> CounterProviders { get; } = [];

        // Don't clone and don't build if already cloned and built. 
        // Don't use with floating runtime versions.
        public bool ReuseBuild { get; set; }

        // Don't clone if already cloned.
        // Can be used with floating versions.
        public bool ReuseSource { get; set; }

        // Full, Heap, Mini
        public string DumpType { get; set; }
        public string DumpOutput { get; set; }
        public bool NoGitIgnore { get; set; }
    }

    /// <summary>
    /// A class that stores all the properties that can be used as part of a cache key for the build.
    /// </summary>
    public class BuildKeyData
    {
        public Dictionary<string, (string DestinationFolder, SourceKeyData SourceKeyData)> Sources { get; set; }
        public string Project { get; set; }
        public string RuntimeVersion { get; set; }
        public string DesktopVersion { get; set; }
        public string AspNetCoreVersion { get; set; }
        public string SdkVersion { get; set; }
        public string Framework { get; set; }
        public string Channel { get; set; }
        public bool PatchReferences { get; set; }
        public Dictionary<string, string> PackageReferences { get; set; }
        public bool NoGlobalJson { get; set; }
        public bool UseRuntimeStore { get; set; }
        public List<string> BuildArguments { get; set; }
        public bool SelfContained { get; set; }
        public string Executable { get; set; }
        public bool Collect { get; set; }
        public string UseMonoRuntime { get; set; }
        public List<string> BuildFiles { get; set; }
        public List<string> BuildArchives { get; set; }
        public List<string> OutputFiles { get; set; }
        public List<string> OutputArchives { get; set; }
        public bool CollectDependencies { get; set; }
        public string DockerLoad { get; set; }
        public string DockerPull { get; set; }
        public string DockerFile { get; set; }
        public string DockerImageName { get; set; }
        public string DockerContextDirectory { get; set; }
    }
}
