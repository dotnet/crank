// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Crank.Controller.Ignore;
using Microsoft.Crank.Models;

namespace Microsoft.Crank.Controller
{
    public class JobConnection
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            Converters = { new ObjectJsonConverter() }
        };
        private static readonly JsonDocumentOptions JsonParseOptions = new()
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };

        readonly HttpClient _httpClient;
        readonly HttpClientHandler _httpClientHandler;

        static readonly HttpClient _downloadHttpClient = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        static List<string> _temporaryFolders = new List<string>();

        private static string _filecache = null;

        // The uri of the server
        private readonly Uri _serverUri;

        private string _serverJobUri;
        private bool _keepAlive;
        private int _keepAliveTimeoutMilliseconds = 5000;
        private int _keepAlivePeriodMilliseconds = 2000;
        private int _uploadBufferSize = 1024 * 1024; // default is 80K which is too small on slow network connections
        private DateTime? _runningUtc;
        private string _jobName;
        private bool _traceDownloaded;
        private bool _traceFinalized;
        private readonly object _traceFinalizationLock = new object();
        private Task _traceFinalizationTask;

        private int _outputCursor;
        private int _buildCursor;
        private Dictionary<string, string> _benchmarkDotNetResults = new Dictionary<string, string>();

        public JobConnection(Job definition, Uri serverUri)
        {
            _httpClientHandler = new HttpClientHandler();
            _httpClientHandler.AllowAutoRedirect = false;
            _httpClientHandler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

            _httpClient = new HttpClient(_httpClientHandler);
            _httpClient.Timeout = Timeout.InfiniteTimeSpan;

            Job = definition;
            _serverUri = serverUri;
        }

        public void ConfigureRelay(string token)
        {
            if (_serverUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Azure Relay authentication requires an HTTPS agent endpoint.");
            }

            ArgumentException.ThrowIfNullOrEmpty(token);
            _httpClient.DefaultRequestHeaders.Remove("ServiceBusAuthorization");
            _httpClient.DefaultRequestHeaders.Add("ServiceBusAuthorization", token);
        }

        public async Task<bool> CheckConnectionAsync()
        {
            try
            {
                using (var cts = new CancellationTokenSource(10000))
                {
                    var response = await _httpClient.GetAsync("", cts.Token);
                    response.EnsureSuccessStatusCode();
                }
            }
            catch
            {
                return false;
            }

            return true;
        }

        public Job Job { get; private set; }

        public string ServerJobUri => _serverJobUri;

        public Uri ServerUri => _serverUri;

        public async Task<string> StartAsync(string jobName)
        {
            _jobName = jobName;

            var content = JsonSerializer.Serialize(Job, JsonOptions);

            Log.Write($"Starting job '{_jobName}' ...");

            Log.Verbose($"POST {Combine(_serverUri, "/jobs")} {content}...");

            var response = await _httpClient.PostAsync(Combine(_serverUri, "/jobs"), new StringContent(content, Encoding.UTF8, "application/json"));
            var responseContent = await response.Content.ReadAsStringAsync();
            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");

            response.EnsureSuccessStatusCode();

            _serverJobUri = Combine(_serverUri, response.Headers.Location.ToString()).ToString();

            Log.Write($"Submitted job: {_serverJobUri}");

            // When a job is submitted it has the state New
            // Waiting for the job to be selected (Initializing), then upload custom files and send the start

            while (true)
            {
                var state = await GetStateAsync();

                if (state == JobState.Failed)
                {
                    throw new Exception("Error while queuing job");
                }

                if (state == JobState.Deleted)
                {
                    throw new Exception("Job was canceled by the agent");
                }
                
                if (state == JobState.Initializing)
                {
                    break;
                }

                await Task.Delay(1000);
            }

            while (true)
            {
                // Once the job is in Initializing (previous loop) we need to download the full state
                // since the source properties might have been changed to dismiss source upload.
                
                Job = await GetJobAsync();

                #region Ensure the job is valid

                if (Job.ServerVersion < 4)
                {
                    throw new Exception($"Invalid server version ({Job.ServerVersion}), please update your server to match this driver version.");
                }

                if (!Job.OperatingSystem.HasValue)
                {
                    throw new InvalidOperationException("Server is required to set ServerJob.OperatingSystem.");
                }

                #endregion

                if (Job.State == JobState.Initializing)
                {
                    Log.Write($"'{_jobName}' has been selected by the server ...");

                    // Start the keep-alive loop before uploading any file as slow networks could otherwise
                    // trigger driver timeouts
                    StartKeepAlive();

                    // Uploading source code
                    var uploadLocalSourceTasks = new List<Task>(Job.Sources.Count);
                    foreach (var (sourceName, source) in Job.Sources)
                    {
                        if (!String.IsNullOrEmpty(source.LocalFolder))
                        {
                            uploadLocalSourceTasks.Add(UploadLocalSourceAsync(sourceName, source.LocalFolder));
                        }
                    }

                    await Task.WhenAll(uploadLocalSourceTasks);

                    // Upload custom package contents
                    foreach (var outputArchiveValue in Job.Options.OutputArchives)
                    {
                        var outputFileSegments = outputArchiveValue.Split(';', 2, StringSplitOptions.RemoveEmptyEntries);

                        string localArchiveFilename = outputFileSegments[0];

                        var tempFolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

                        if (Directory.Exists(tempFolder))
                        {
                            Directory.Delete(tempFolder, true);
                        }

                        Directory.CreateDirectory(tempFolder);

                        _temporaryFolders.Add(tempFolder);

                        // Download the archive, while pinging the server to keep the job alive
                        if (outputArchiveValue.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            localArchiveFilename = await DownloadTemporaryFileAsync(localArchiveFilename);
                        }

                        ZipFile.ExtractToDirectory(localArchiveFilename, tempFolder);

                        if (outputFileSegments.Length > 1)
                        {
                            Job.Options.OutputFiles.Add(Path.Combine(tempFolder, "*.*") + ";" + outputFileSegments[1]);
                        }
                        else
                        {
                            Job.Options.OutputFiles.Add(Path.Combine(tempFolder, "*.*"));
                        }
                    }
                

                    // Upload custom build package contents
                    foreach (var buildArchiveValue in Job.Options.BuildArchives)
                    {
                        var buildFileSegments = buildArchiveValue.Split(';', 2, StringSplitOptions.RemoveEmptyEntries);

                        string localArchiveFilename = buildFileSegments[0];

                        var tempFolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

                        if (Directory.Exists(tempFolder))
                        {
                            Directory.Delete(tempFolder, true);
                        }

                        Directory.CreateDirectory(tempFolder);

                        _temporaryFolders.Add(tempFolder);

                        // Download the archive, while pinging the server to keep the job alive
                        if (buildArchiveValue.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            localArchiveFilename = await DownloadTemporaryFileAsync(localArchiveFilename);
                        }

                        ZipFile.ExtractToDirectory(localArchiveFilename, tempFolder);

                        if (buildFileSegments.Length > 1)
                        {
                            Job.Options.BuildFiles.Add(Path.Combine(tempFolder, "*.*") + ";" + buildFileSegments[1]);
                        }
                        else
                        {
                            Job.Options.BuildFiles.Add(Path.Combine(tempFolder, "*.*"));
                        }
                    }

                    // Uploading build files
                    if (Job.Options.BuildFiles.Any())
                    {
                        foreach (var buildFileValue in Job.Options.BuildFiles)
                        {
                            await HandleBuildFileAsync(buildFileValue);
                        }
                    }

                    // Uploading attachments
                    if (Job.Options.OutputFiles.Any())
                    {
                        foreach (var outputFileValue in Job.Options.OutputFiles)
                        {
                            var outputFileSegments = outputFileValue.Split(';', 2, StringSplitOptions.RemoveEmptyEntries);

                            var shouldSearchRecursively = outputFileSegments[0].Contains("**");
                            outputFileSegments[0] = outputFileSegments[0].Replace("**\\", "").Replace("**/", "");

                            var someFilesWereUploaded = false;

                            // If the argument doesn't contain a folder, it can fail the next statement, so assume it's using the local folder
                            if (Path.GetDirectoryName(outputFileSegments[0]) == String.Empty)
                            {
                                outputFileSegments[0] = Path.Combine(".", outputFileSegments[0]);
                            }

                            var tempFilename = Path.GetFullPath(Path.GetRandomFileName(), Path.GetTempPath()) + ".zip";

                            using (var archive = ZipFile.Open(tempFilename, ZipArchiveMode.Create))
                            {
                                foreach (var resolvedFile in Directory.GetFiles(Path.GetDirectoryName(outputFileSegments[0]), Path.GetFileName(outputFileSegments[0]), shouldSearchRecursively ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                                {
                                    var resolvedFileWithDestination = resolvedFile;

                                    var localPath = resolvedFile.Substring(Path.GetDirectoryName(outputFileSegments[0]).Length).TrimStart('/', '\\');

                                    if (outputFileSegments.Length > 1)
                                    {
                                        localPath = outputFileSegments[1] + Path.GetDirectoryName(resolvedFile).Substring(Path.GetDirectoryName(outputFileSegments[0]).Length) + "/" + Path.GetFileName(resolvedFileWithDestination);
                                    }

                                    archive.CreateEntryFromFile(resolvedFile, localPath);

                                    Log.Write($"File added: {resolvedFile}");

                                    someFilesWereUploaded = true;
                                }
                            }

                            if (!someFilesWereUploaded)
                            {
                                Log.WriteWarning($"The argument '{outputFileSegments[0]}' didn't match any existing file.");
                            }
                            else
                            {
                                var result = await UploadFileAsync(tempFilename, Combine(_serverJobUri, "/attachment/zip"), gzipped: false);

                                if (result != 0)
                                {
                                    throw new Exception("Error while uploading output files");
                                }
                            }
                        }
                    }

                    response = await _httpClient.PostAsync(Combine(_serverJobUri, "/start"), new StringContent(""));
                    responseContent = await response.Content.ReadAsStringAsync();
                    Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");
                    response.EnsureSuccessStatusCode();

                    Log.Write($"'{_jobName}' is now building ... {_serverJobUri}/buildlog");

                    break;
                }
                else
                {
                    await Task.Delay(1000);
                }
            }

            // Tracking the job until it stops

            // TODO: Add a step on the server before build and start, such that start can be as fast as possible
            // "start" => "build"
            // + new start call

            var currentState = await GetStateAsync();

            while (true)
            {
                var previouState = currentState;
                currentState = await GetStateAsync();

                if (currentState == JobState.Running)
                {
                    if (previouState != JobState.Running)
                    {
                        Log.Write($"'{_jobName}' is running ... {_serverJobUri}/output");
                        _runningUtc = DateTime.UtcNow;
                    }

                    return _serverJobUri;
                }
                else if (currentState == JobState.Failed)
                {
                    Log.Write($"'{_jobName}' failed on agent, stopping...");

                    // Refreshing Job state to display the error
                    Job = await GetJobAsync();

                    Log.WriteError(Job.Error, notime: true);

                    // Returning will also send a Delete message to the server
                    return null;
                }
                else if (currentState == JobState.NotSupported)
                {
                    Log.Write("Server does not support this job configuration.");
                    return null;
                }
                else if (currentState == JobState.Stopped)
                {
                    Log.Write($"'{_jobName}' finished");

                    // If there is no ReadyStateText defined, the server will never be in Running state
                    // and we'll reach the Stopped state eventually, but that's a normal behavior.
                    if (Job.WaitForExit)
                    {
                        return Job.Url;
                    }

                    throw new Exception("Job finished unexpectedly");
                }
                else
                {
                    await Task.Delay(1000);
                }
            }
        }

        private async Task UploadLocalSourceAsync(string sourceName, string sourceDir)
        {
            // Zipping the folder
            var tempFilename = Path.GetTempFileName();
            File.Delete(tempFilename);

            Log.Write($"Using local folder: \"{sourceDir}\"");

            DoCreateFromDirectory(sourceDir, tempFilename);

            var uploadUri = $"{Combine(_serverJobUri, "/source")}?sourceName={sourceName}";
            var result = await UploadFileAsync(tempFilename, uploadUri, gzipped: false);

            File.Delete(tempFilename);

            if (result != 0)
            {
                throw new Exception("Error while uploading source files");
            }
        }

        private async Task HandleBuildFileAsync(string buildFileValue)
        {
            var buildFileSegments = buildFileValue.Split(';', 2, StringSplitOptions.RemoveEmptyEntries);

            var isRemoteFile = buildFileSegments[0].StartsWith("http", StringComparison.OrdinalIgnoreCase);

            if (isRemoteFile)
            {
                var downloadFiles = buildFileSegments[0];

                var fileName = downloadFiles[(downloadFiles.LastIndexOf('/') + 1)..];
                var downDestination = Path.Combine(Path.GetTempPath(), fileName);

                Log.Write($"Downloading build file from '{downloadFiles}' to '{downDestination}'");

                await _downloadHttpClient.DownloadFileAsync(downloadFiles, _serverJobUri, downDestination);

                if (buildFileSegments.Length > 1)
                {
                    downDestination += ";" + buildFileSegments[1] + "/" + Path.GetFileName(downDestination);
                }

                var result = await UploadFileAsync(downDestination, _serverJobUri + "/build");

                if (result != 0)
                {
                    throw new Exception("Error while uploading build files");
                }
            }
            else
            {
                var localFiles = buildFileSegments[0];
                var shouldSearchRecursively = localFiles.Contains("**");
                localFiles = localFiles.Replace("**\\", "").Replace("**/", "");

                foreach (var resolvedFile in Directory.GetFiles(Path.GetDirectoryName(localFiles), Path.GetFileName(localFiles), shouldSearchRecursively ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                {
                    var resolvedFileWithDestination = resolvedFile;

                    if (buildFileSegments.Length > 1)
                    {
                        resolvedFileWithDestination += ";" + buildFileSegments[1] + Path.GetDirectoryName(resolvedFile).Substring(Path.GetDirectoryName(localFiles).Length) + "/" + Path.GetFileName(resolvedFileWithDestination);
                    }

                    var result = await UploadFileAsync(resolvedFileWithDestination, _serverJobUri + "/build");

                    if (result != 0)
                    {
                        throw new Exception("Error while uploading build files");
                    }
                }
            }
        }

        /// <summary>
        /// Stops the job on the server without deleting it.
        /// </summary>
        public async Task StopAsync(bool collectDump = false)
        {
            StopKeepAlive();

            Log.Write($"Stopping job '{_jobName}' ...");

            var dumpQuery = collectDump ? "?collectDump=true" : "";
            var response = await _httpClient.PostAsync(Combine(_serverJobUri, $"/stop{dumpQuery}"), new StringContent(""));
            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");
            var jobStoppedUtc = DateTime.UtcNow;

            // Wait for Stop state
            while (true)
            {
                await Task.Delay(1000);

                var state = await GetStateAsync();

                if (state == JobState.Stopped || state == JobState.Failed)
                {
                    break;
                }

                if (DateTime.UtcNow - jobStoppedUtc > TimeSpan.FromSeconds(30))
                {
                    // The job needs to be deleted
                    Log.Write($"Server didn't stop the job in the expected time, deleting it ...");

                    break;
                }
            }
        }

        /// <summary>
        /// Deletes the job on the server.
        /// </summary>
        public async Task DeleteAsync()
        {
            Log.Write($"Deleting job '{_jobName}' ...");

            Log.Verbose($"DELETE {_serverJobUri}...");
            var response = await _httpClient.DeleteAsync(_serverJobUri);
            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Log.Write($@"Server job was not found, it must have been aborted. Possible cause:
                            - Issue while cloning the repository (GitHub unresponsive)
                            - Issue while restoring (MyGet/NuGet unresponsive)
                            - Issue while building
                            - Issue while running (Timeout)"
                );
            }

            response.EnsureSuccessStatusCode();
        }


        /// <summary>
        /// Downloads the whole job including the measurements.
        /// </summary>
        public async Task<bool> TryUpdateJobAsync(CancellationToken cancellationToken = default)
        {
            Log.Verbose($"GET {_serverJobUri}...");
            using var response = await _httpClient.GetAsync(_serverJobUri, cancellationToken);
            var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode} {responseContent}");

            if(response.StatusCode == HttpStatusCode.NotFound || String.IsNullOrEmpty(responseContent))
            {
                return false;
            }
            else
            {
                try
                {
                    Job = JsonSerializer.Deserialize<Job>(responseContent, JsonOptions);
                }
                catch
                {
                    Log.Write($"ERROR while deserializing state on {_serverJobUri}");
                    return false;
                }

                return true;
            }
        }

        public async Task ClearMeasurements()
        {
            Log.Verbose($"POST {_serverJobUri}/resetstats...");
            var response = await _httpClient.PostAsync(Combine(_serverJobUri, "/resetstats"), new StringContent(""));
            var responseContent = await response.Content.ReadAsStringAsync();
            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");

            response.EnsureSuccessStatusCode();
        }

        public async Task FlushMeasurements()
        {
            Log.Verbose($"POST {_serverJobUri}/measurements/flush...");
            var response = await _httpClient.PostAsync(Combine(_serverJobUri, "/measurements/flush"), new StringContent(""));
            var responseContent = await response.Content.ReadAsStringAsync();
            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode}");

            response.EnsureSuccessStatusCode();
        }

        /// <summary>
        /// Returns the current state of the job.
        /// </summary>
        public async Task<JobState> GetStateAsync()
        {
            var delays = new[] { 100, 500, 1000 };

            for (var i = 0; i < delays.Length; i++)
            {
                HttpResponseMessage response;
                string responseContent;

                try
                {
                    Log.Verbose($"GET {_serverJobUri}/state...");
                    response = await _httpClient.GetAsync(Combine(_serverJobUri, "/state"));
                    responseContent = await response.Content.ReadAsStringAsync();
                }
                catch
                {
                    Log.Verbose($"Retrying ({i+1})");
                    await Task.Delay(delays[i]);
                    continue;
                }

                Log.Verbose($"{(int)response.StatusCode} {response.StatusCode} {responseContent}");

                if (response.StatusCode == HttpStatusCode.NotFound || String.IsNullOrEmpty(responseContent))
                {
                    return JobState.Failed;
                }
                else
                {
                    try
                    {
                        return Enum.Parse<JobState>(responseContent);
                    }
                    catch
                    {
                        Log.Write($"ERROR while reading state on {_serverJobUri}");
                        return JobState.Failed;
                    }
                }
            }

            Log.Write($"ERROR while getting state on {_serverJobUri}");
            return JobState.Failed;
        }

        /// <summary>
        /// Starts a thread that keeps the job alive on the server.
        /// </summary>
        public void StartKeepAlive()
        {
            if (_keepAlive)
            {
                return;
            }

            _keepAlive = true;

            Task.Run(async () =>
            {
                while (_keepAlive)
                {
                    try
                    {
                        var start = DateTime.UtcNow;

                        // Ping server job to keep it alive
                        Log.Verbose($"GET {_serverJobUri}/touch...");
                        var response = await _httpClient.GetAsync(Combine(_serverJobUri, "/touch"), new CancellationTokenSource(_keepAliveTimeoutMilliseconds).Token);

                        // Detect if the job has timed out. This doesn't account for any other service
                        if (Job.Timeout > 0 && _runningUtc != null && DateTime.UtcNow - _runningUtc > TimeSpan.FromSeconds(Job.Timeout))
                        {
                            Log.Write($"'{_jobName}' has timed out, stopping...");
                            await FinalizeTraceBeforeDumpAsync(collectDump: true);
                            await StopAsync(collectDump: true);
                        }

                        var timeTakenForPing = (int)(DateTime.UtcNow - start).TotalMilliseconds;

                        // To send a ping every 2s (_keepAlivePeriodMilliseconds) we substract the time taken to execute the previous ping
                        if (timeTakenForPing < _keepAlivePeriodMilliseconds)
                        {
                            await Task.Delay(_keepAlivePeriodMilliseconds - timeTakenForPing);
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Write($"Could not ping the agent on '{_serverUri.Host}:{_serverUri.Port}', retrying ...");
                        Log.Verbose(e.ToString());

                        await Task.Delay(100);
                    }
                }
            });

            if (Job.Options.DisplayBuild)
            {
                Task.Run(async () =>
                {
                    while (_keepAlive)
                    {
                        try
                        {
                            Log.DisplayOutput(await StreamBuildLogAsync());
                        }
                        finally
                        {
                            await Task.Delay(500);
                        }
                    }
                });
            }

            if (Job.Options.DisplayOutput)
            {
                Task.Run(async () =>
                {
                    while (_keepAlive)
                    {
                        try
                        {
                            Log.DisplayOutput(await StreamOutputAsync());
                        }
                        finally
                        {
                            await Task.Delay(500);
                        }
                    }
                });
            }
        }

        public void StopKeepAlive()
        {
            _keepAlive = false;
        }

        public async Task FinalizeTraceBeforeDumpAsync(bool collectDump = false)
        {
            if (!Job.DumpProcess && !collectDump)
            {
                return;
            }

            if (!Job.DotNetTrace && !Job.Collect && !Job.Profile ||
                await GetStateAsync() != JobState.Running)
            {
                return;
            }

            // Finalize the trace while the target process is still alive. The
            // trace is downloaded after shutdown so the dump is captured as
            // soon as possible against the same address space.
            try
            {
                await GetTraceFinalizationTask();
            }
            catch (Exception e)
            {
                Log.WriteWarning($"Error while finalizing trace for '{Job.Service}'");
                Log.Verbose(e.Message);
            }
        }

        public async Task DownloadTraceAsync()
        {
            if (_traceDownloaded || !Job.DotNetTrace && !Job.Collect && !Job.Profile)
            {
                return;
            }

            if (await GetStateAsync() != JobState.Stopped)
            {
                return;
            }

            var info = await GetInfoAsync();
            var os = Enum.Parse<Models.OperatingSystem>(info["os"]?.ToString() ?? "linux", ignoreCase: true);

            var traceExtension = ".nettrace";

            if (Job.ProfileType == Job.UltraProfileType)
            {
                traceExtension = ".json.gz";
            }

            if (Job.DotNetTrace || Job.ProfileType == Job.DotnetTraceProfileType)
            {
                traceExtension = ".nettrace";
            }

            if (Job.Collect || Job.ProfileType == Job.PerfViewProfileType)
            {
                traceExtension = os == Models.OperatingSystem.Windows
                    ? ".etl.zip"
                    : ".trace.zip"
                    ;
            }

            try
            {
                var traceDestination = Job.Options.TraceOutput;

                if (String.IsNullOrWhiteSpace(traceDestination))
                {
                    traceDestination = Job.Service;
                }

                if (!traceDestination.EndsWith(traceExtension, StringComparison.OrdinalIgnoreCase))
                {
                    traceDestination = traceDestination + "." + DateTime.Now.ToString("MM-dd-HH-mm-ss") + traceExtension;
                }

                await GetTraceFinalizationTask();

                Log.Write($"Downloading trace file {traceDestination} ...");

                try
                {
                    StartKeepAlive();
                    var uri = Combine(_serverJobUri, "/trace");
                    await _httpClient.DownloadFileWithProgressAsync(uri, _serverJobUri, traceDestination);

                    if (Job.ProfileType == Job.UltraProfileType)
                    {
                        Log.Write($"The file can be visualized with in https://profiler.firefox.com/");
                    }
                }
                catch (Exception e)
                {
                    var traceError = e.ToString();
                    if (e is HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                    {
                        try
                        {
                            using var refreshTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            if (await TryUpdateJobAsync(refreshTimeout.Token) && !String.IsNullOrEmpty(Job.Error))
                            {
                                traceError = Job.Error;
                            }
                        }
                        catch (Exception refreshError) when (refreshError is HttpRequestException or OperationCanceledException)
                        {
                            Log.Verbose($"Could not retrieve the trace collection error: {refreshError.Message}");
                        }
                    }

                    Log.WriteError($"The trace was not captured on the server: " + traceError);
                }
                finally
                {
                    StopKeepAlive();
                }

                _traceDownloaded = true;
            }
            catch (Exception e)
            {
                Log.WriteWarning($"Error while fetching trace for '{Job.Service}'");
                Log.Verbose(e.Message);
            }
        }

        private Task GetTraceFinalizationTask()
        {
            lock (_traceFinalizationLock)
            {
                if (_traceFinalized)
                {
                    return Task.CompletedTask;
                }

                return _traceFinalizationTask ??= FinalizeTraceAsync();
            }
        }

        private async Task FinalizeTraceAsync()
        {
            try
            {
                await CollectTracesAsync();
            }
            finally
            {
                lock (_traceFinalizationLock)
                {
                    _traceFinalizationTask = null;
                }
            }
        }

        private async Task CollectTracesAsync()
        {
            if (_traceFinalized)
            {
                return;
            }

            Log.Write($"Server is collecting trace file, this can take up to 1 minute");

            var uri = Combine(_serverJobUri, "/trace");
            var response = await _httpClient.PostAsync(uri, new StringContent(""));
            response.EnsureSuccessStatusCode();

            while (true)
            {
                var state = await GetStateAsync();

                if (state == JobState.TraceCollecting)
                {
                    Console.Write(".");
                }
                else
                {
                    break;
                }

                await Task.Delay(1000);
            }

            Console.WriteLine();

            _traceFinalized = true;
        }

        public async Task DownloadDumpAsync()
        {
            if (!Job.DumpProcess)
            {
                return;
            }

            // We can only download the dump for a job that has been stopped
            if (await GetStateAsync() != JobState.Stopped)
            {
                return;
            }

            try
            {
                var dumpExtension = ".dmp";

                var dumpDestination = Job.Options.DumpOutput;

                if (String.IsNullOrWhiteSpace(dumpDestination))
                {
                    dumpDestination = Job.Service;
                }

                if (!dumpDestination.EndsWith(dumpExtension, StringComparison.OrdinalIgnoreCase))
                {
                    dumpDestination = dumpDestination + "." + DateTime.Now.ToString("MM-dd-HH-mm-ss") + dumpExtension;
                }

                Log.Write($"Downloading dump file {dumpDestination} ...");

                try
                {
                    StartKeepAlive();
                    var uri = Combine(_serverJobUri, "/dump");
                    await _httpClient.DownloadFileWithProgressAsync(uri, _serverJobUri, dumpDestination);
                }
                catch (Exception e)
                {
                    Log.Write($"The dump was not captured on the server: " + e.ToString());
                }
                finally
                {
                    StopKeepAlive();
                }
            }
            catch (Exception e)
            {
                Log.WriteWarning($"Error while fetching dump for '{Job.Service}'");
                Log.Verbose(e.Message);
            }
        }

        public async Task DownloadAssetsAsync(string dependency)
        {
            // Fetch published folder
            if (Job.Options.Fetch)
            {
                try
                {
                    var fetchDestination = Job.Options.FetchOutput;

                    if (String.IsNullOrEmpty(fetchDestination) || !fetchDestination.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        // If it does not end with a *.zip then we add a DATE.zip to it
                        if (String.IsNullOrEmpty(fetchDestination))
                        {
                            fetchDestination = dependency;
                        }

                        fetchDestination = fetchDestination + "." + DateTime.Now.ToString("MM-dd-HH-mm-ss") + ".zip";
                    }

                    Log.Write($"Creating published assets '{fetchDestination}' ...");

                    try
                    {
                        StartKeepAlive();
                        await _httpClient.DownloadFileWithProgressAsync(Combine(_serverJobUri, "/fetch"), _serverJobUri, fetchDestination);
                    }
                    finally
                    {
                        StopKeepAlive();
                    }
                }
                catch (Exception e)
                {
                    Log.Write($"Error while fetching published assets for '{dependency}'");
                    Log.Verbose(e.Message);
                }
            }

            // Download individual files
            if (Job.Options.DownloadFiles != null && Job.Options.DownloadFiles.Any())
            {
                foreach (var file in Job.Options.DownloadFiles)
                {
                    Log.Write($"Downloading file '{file}' for '{dependency}'");

                    try
                    {
                        StartKeepAlive();
                        await DownloadFileAsync(file, Job.Options.DownloadFilesOutput);
                    }
                    catch (Exception e)
                    {
                        Log.WriteError($"Error while downloading file {file}, skipping ...");
                        Log.Verbose(e.Message);
                        continue;
                    }
                    finally
                    {
                        StopKeepAlive();
                    }
                }
            }
        }

        public async Task DownloadBenchmarkDotNetResultsAsync()
        {
            // Download results files

            foreach (var pattern in new [] { "brief.json", "default.md" })
            {
                foreach (var path in await ListFilesAsync("BenchmarkDotNet.Artifacts/results/*-" + pattern))
                {
                    Log.Verbose($"Downloading {Path.GetFileName(path)}");
                    _benchmarkDotNetResults[path] = await DownloadFileContentAsync(path);
                }
            }
        }

        public IEnumerable<JsonObject> GetBenchmarkDotNetBenchmarks()
        {
            foreach (var jsonResults in _benchmarkDotNetResults.Where(x => x.Key.EndsWith("brief.json")))
            {
                var brief = JsonNode.Parse(jsonResults.Value, documentOptions: JsonParseOptions).AsObject();
                var benchmarks = brief["Benchmarks"]?.AsArray();

                foreach (var benchmark in benchmarks)
                {
                    yield return benchmark?.AsObject();
                }
            }
        }

        public void DisplayBenchmarkDotNetResults()
        {
            foreach (var markdownResult in _benchmarkDotNetResults.Where(x => x.Key.EndsWith("default.md")))
            {
                // Remove default markdown formatting
                Console.WriteLine(markdownResult.Value.Replace("**", ""));
            }
        }

        private void DoCreateFromDirectory(string sourceDirectoryName, string destinationArchiveFileName)
        {
            sourceDirectoryName = Path.GetFullPath(sourceDirectoryName);

            // We ensure the name ends with '\' or '/'
            if (!sourceDirectoryName.EndsWith(Path.AltDirectorySeparatorChar))
            {
                sourceDirectoryName += Path.AltDirectorySeparatorChar;
            }

            destinationArchiveFileName = Path.GetFullPath(destinationArchiveFileName);

            using var archive = ZipFile.Open(destinationArchiveFileName, ZipArchiveMode.Create);

            foreach (var (fullPath, relPath) in GetLocalFolderFilePaths(sourceDirectoryName))
            {
                Log.Verbose($"Adding {relPath}");
                archive.CreateEntryFromFile(fullPath, relPath);
            }
        }

        private IEnumerable<(string FullPath, string RelativePath)> GetLocalFolderFilePaths(string sourceDirectoryPath)
        {
            var ignoreFile = Job.Options.NoGitIgnore
                ? new IgnoreFile()
                : IgnoreFile.Parse(Path.Combine(sourceDirectoryPath, ".gitignore"));

            if (ignoreFile.Rules.Any())
            {
                Log.Verbose(".gitignore file found");
            }

            foreach (var gitFile in ignoreFile.ListDirectory(sourceDirectoryPath))
            {
                var localPath = gitFile.Path.Substring(sourceDirectoryPath.Length);
                yield return (gitFile.Path, localPath);
            }
        }

        private async Task<int> UploadFileAsync(string filename, string uri, bool gzipped = true)
        {
            try
            {
                var outputFileSegments = filename.Split(';');
                var uploadFilename = outputFileSegments[0];

                if (!File.Exists(uploadFilename))
                {
                    Console.WriteLine($"File '{uploadFilename}' could not be loaded.");
                    return 8;
                }

                Log.Write($"Uploading {filename} ({(new FileInfo(uploadFilename).Length / 1024):n0}KB)");

                var destinationFilename = outputFileSegments.Length > 1
                    ? outputFileSegments[1]
                    : Path.GetFileName(uploadFilename);

                using (var request = new HttpRequestMessage(HttpMethod.Post, uri))
                {
                    using var fileStream = 
                        uploadFilename.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? await _downloadHttpClient.GetStreamAsync(uploadFilename)
                        : new FileStream(uploadFilename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.Asynchronous | FileOptions.SequentialScan)
                        ;

                    // Use a 1MB buffer instead of the default one (80K)
                    // The buffer is pooled internally, and on slow networks (VPN) upload can be slower

                    using (var fileContent = new StreamContent(fileStream, _uploadBufferSize))
                    {
                        request.Content = fileContent;

                        if (Job.ServerVersion >= 5 && gzipped)
                        {
                            request.Content = new CompressedContent(request.Content);
                        }

                        request.Headers.Add("id", Job.Id.ToString());
                        request.Headers.Add("destinationFilename", destinationFilename);

                        await _httpClient.SendAsync(request);
                    }
                }
            }
            catch (Exception e)
            {
                throw new InvalidOperationException($"An error occurred while uploading a file.", e);
            }

            return 0;
        }

        public class CompressedContent : HttpContent
        {
            private HttpContent _content;

            public CompressedContent(HttpContent content)
            {
                _content = content;

                // copy the headers from the original content
                foreach (KeyValuePair<string, IEnumerable<string>> header in _content.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                Headers.ContentEncoding.Add("gzip");
            }

            protected override bool TryComputeLength(out long length)
            {
                length = -1;

                return false;
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                using var compressedStream = new GZipStream(stream, CompressionMode.Compress, leaveOpen: true);
                await _content.CopyToAsync(compressedStream);
            }
        }

        private async Task<string> DownloadTemporaryFileAsync(string uri)
        {
            if (_filecache == null)
            {
                _filecache = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            }

            Directory.CreateDirectory(_filecache);

            _temporaryFolders.Add(_filecache);

            var filehashname = Path.Combine(_filecache, uri.GetHashCode().ToString());

            if (!File.Exists(filehashname))
            {
                await _downloadHttpClient.DownloadFileAsync(uri, _serverJobUri, filehashname);
            }

            return filehashname;
        }

        private static void CleanTemporaryFiles()
        {
            foreach (var temporaryFolder in _temporaryFolders)
            {
                if (temporaryFolder != null && Directory.Exists(temporaryFolder))
                {
                    Directory.Delete(temporaryFolder, true);
                }
            }
        }

        public async Task DownloadBuildLogAsync()
        {
            if (!Job.Options.DownloadBuildLog)
            {
                return;
            }

            const string logExtension = ".log";
            var downloadDestination = Job.Options.DownloadBuildLogOutput;

            if (String.IsNullOrWhiteSpace(downloadDestination))
            {
                downloadDestination = Job.Service;
            }

            if (!downloadDestination.EndsWith(logExtension, StringComparison.OrdinalIgnoreCase))
            {
                downloadDestination = downloadDestination + "." + DateTime.Now.ToString("MM-dd-HH-mm-ss") + logExtension;
            }

            Log.Write($"Downloading build log from {_serverUri.Host} to '{downloadDestination}'");

            try
            {
                StartKeepAlive();
                var uri = Combine(_serverJobUri, "/buildlog");
                await _httpClient.DownloadFileAsync(uri, _serverJobUri, downloadDestination);
            }
            finally
            {
                StopKeepAlive();
            }
        }

        public async Task<string> StreamOutputAsync()
        {
            var uri = Combine(_serverJobUri, "/output/" + _outputCursor);

            var jsonLines = await _httpClient.GetStringAsync(uri);
            var lines = JsonSerializer.Deserialize<string[]>(jsonLines, JsonOptions);

            _outputCursor += lines.Length;

            using (var sw = new StringWriter())
            {
                foreach (var line in lines)
                {
                    sw.WriteLine($"[{_jobName}] {line}");
                }

                return sw.ToString();
            }
        }

        public async Task<string> StreamBuildLogAsync()
        {
            var uri = Combine(_serverJobUri, "/buildlog/" + _buildCursor);

            var jsonLines = await _httpClient.GetStringAsync(uri);
            var lines = JsonSerializer.Deserialize<string[]>(jsonLines, JsonOptions);

            _buildCursor += lines.Length;

            using (var sw = new StringWriter())
            {
                foreach (var line in lines)
                {
                    sw.WriteLine($"[{_jobName}] {line}");
                }

                return sw.ToString();
            }
        }

        public async Task DownloadOutputAsync()
        {
            if (!Job.Options.DownloadOutput)
            {
                return;
            }

            const string logExtension = ".log";
            var downloadDestination = Job.Options.DownloadOutputOutput;

            if (String.IsNullOrWhiteSpace(downloadDestination))
            {
                downloadDestination = Job.Service;
            }

            if (!downloadDestination.EndsWith(logExtension, StringComparison.OrdinalIgnoreCase))
            {
                downloadDestination = downloadDestination + "." + DateTime.Now.ToString("MM-dd-HH-mm-ss") + logExtension;
            }

            Log.Write($"Downloading job output from {_serverUri.Host} to '{downloadDestination}'");

            try
            {
                StartKeepAlive();
                var uri = Combine(_serverJobUri, "/output");
                await _httpClient.DownloadFileAsync(uri, _serverJobUri, downloadDestination);
            }
            finally
            {
                StopKeepAlive();
            }
        }

        public async Task DownloadFileAsync(string file, string output)
        {
            // Is it a globing pattern or a single file?
            // Don't process a filename without * with ListFilesAsync as is could match multiple files
            if (file.Contains('*'))
            {
                var files = await ListFilesAsync(file);

                foreach (var f in files)
                {
                    var uri = Combine(_serverJobUri, "/download?path=" + HttpUtility.UrlEncode(f));
                    Log.Verbose("GET " + uri);

                    var filename = Path.Combine(output ?? "", f);
                    filename = Path.GetFullPath(filename);

                    if (!Directory.Exists(Path.GetDirectoryName(filename)))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(filename));
                    }

                    Log.Write($"Downloading '{filename}'");

                    await _httpClient.DownloadFileAsync(uri, _serverJobUri, filename);
                }
            }
            else
            {
                var uri = Combine(_serverJobUri, "/download?path=" + HttpUtility.UrlEncode(file));
                Log.Verbose("GET " + uri);

                if (file.StartsWith("~/") || file.StartsWith("~\\"))
                {
                    file = file.Substring(2);
                }

                var filename = Path.Combine(output ?? "", Path.GetFileName(file));
                filename = Path.GetFullPath(filename);

                if (!Directory.Exists(Path.GetDirectoryName(filename)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(filename));
                }

                Log.Write($"Downloading '{filename}'");

                await _httpClient.DownloadFileAsync(uri, _serverJobUri, filename);
            }
        }

        public async Task<IEnumerable<string>> ListFilesAsync(string pattern)
        {
            var uri = Combine(_serverJobUri, "/list?path=" + HttpUtility.UrlEncode(pattern));
            Log.Verbose("GET " + uri);

            var response = await _httpClient.GetStringAsync(uri);
            var fileNames = JsonSerializer.Deserialize<string[]>(response, JsonOptions);

            return fileNames;
        }

        public async Task<string> DownloadFileContentAsync(string file)
        {
            var uri = Combine(_serverJobUri, "/download?path=" + HttpUtility.UrlEncode(file));
            Log.Verbose("GET " + uri);

            return await _httpClient.DownloadFileContentAsync(uri);
        }

        public async Task<Dictionary<string, object>> GetInfoAsync()
        {
            var uri = Combine(_serverUri, "/info");
            var response = await _httpClient.GetStringAsync(uri);

            return JsonSerializer.Deserialize<Dictionary<string, object>>(response, JsonOptions);
        }

        /// <summary>
        /// Returns the list of active jobs.
        /// </summary>
        public async Task<IEnumerable<JobView>> GetQueueAsync()
        {
            Log.Verbose($"GET {Combine(_serverUri, "/jobs")} ...");
            var response = await _httpClient.GetAsync(Combine(_serverUri, "/jobs"));
            response.EnsureSuccessStatusCode();

            var responseContent = await response.Content.ReadAsStringAsync();

            Log.Verbose($"{(int)response.StatusCode} {response.StatusCode} {responseContent}");

            return JsonSerializer.Deserialize<JobView[]>(responseContent, JsonOptions);
        }      
        
        public async Task<Job> GetJobAsync()
        {
            Log.Verbose($"GET {_serverJobUri}...");
            
            var response = await _httpClient.GetAsync(_serverJobUri);
            var responseContent = await response.Content.ReadAsStringAsync();

            response.EnsureSuccessStatusCode();

            return JsonSerializer.Deserialize<Job>(responseContent, JsonOptions);
        }

        private static string Combine(string uri1, string uri2)
        {
            uri1 = uri1.TrimEnd('/');
            uri2 = uri2.TrimStart('/');
            return String.Concat(uri1, "/", uri2);
        }

        private static string Combine(Uri uri1, string uri2)
        {
            return Combine(uri1.ToString(), uri2);
        }
    }
}
