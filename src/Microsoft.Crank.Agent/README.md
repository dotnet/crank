# Crank Benchmarks Agent

## Usage

```
Usage: crank-agent [options]

Options:
  -?|-h|--help           Show help information
  -u|--url               URL for Rest APIs. Default is 'http://*:5010'.
  -n|--hostname          Hostname for benchmark server. Default is 'SEBROS-SURLAP3'.
  -nd|--docker-hostname  Hostname for benchmark server when running Docker on a different
                         hostname.
  --hardware             Hardware descriptor. Optional.
  --dotnethome           Folder to reuse for sdk and runtime installs.
  --relay                Connection string or environment variable name of the Azure Relay
                         Hybrid Connection to listen to. e.g.,
                         Endpoint=sb://mynamespace.servicebus.windows.net;...
  --relay-path           The hybrid connection name used to bind this agent. If not set the
                         --relay argument must contain 'EntityPath={name}'
  --relay-enable-http    Activates the HTTP port even if Azure Relay is used.
  --hardware-version     Hardware version (e.g, D3V2, Z420, ...). Optional.
  --no-cleanup           Don't kill processes or delete temp directories.
  --build-path           The path where applications are built.
  --build-timeout        Maximum duration of build task in minutes. Default 10 minutes.
  --service              Enables Crank.Agent to run as a windows service
```

## Azure Relay hosting

The agent uses [Passerelle](https://www.nuget.org/packages/Passerelle) to serve its
API over Azure Relay Hybrid Connections. `--relay` replaces the local HTTP
listener; add `--relay-enable-http` to serve the same API on both Relay and the
configured `--url`. Without `--relay`, the agent continues to use Kestrel only.

Supply a connection string with Listen permission through an environment variable
and pass its name to `--relay`. `--relay-path` overrides its `EntityPath`.
Managed identity and client certificate listener authentication remain supported
and take precedence over SAS credentials in the connection string. Both local
and Relay listeners allow request bodies up to 10 GiB, subject to Azure Relay
service limits.

## Building the Docker image

From the repository root:

```sh
docker build -t crank-agent -f docker/agent/Dockerfile .
```

The Ubuntu image always attempts to install OpenSSL debug symbols for profiling.
Ubuntu's debug-symbol repository can lag behind security updates, so the image
build logs a warning and continues without the symbols if matching packages are
unavailable. Current OpenSSL packages are not downgraded.

## Security

The agent accepts trusted job definitions that can execute arbitrary programs and
scripts. Do not expose its HTTP API to untrusted callers. Use authenticated Azure
Relay or restrict access through your network and an authenticated reverse proxy.
Enabling `--relay-enable-http` also exposes the ordinary HTTP API; protect it
separately.

HTTPS downloads of SDKs, installer scripts, tools, and other artifacts validate
server certificates using platform trust. Install your private CA in the trust
store of the machine or container performing the download rather than disabling
validation. Self-signed benchmark targets remain supported for the agent's
benchmark shutdown requests, separately from artifact downloads.

The `/jobs/{id}/invoke` endpoint is available only for running benchmark jobs.
Requests and redirects must remain on the benchmark target's scheme, host, and
port. Private benchmark addresses are supported.

## Running Crank.Agent as a service

At the moment, only Windows service is supported.

Deploy the agent as a dotnet tool (or published), and register the windows service with

```
dotnet tool install -g Microsoft.Crank.Agent --version "0.2.0-*" 
sc.exe create "CrankAgentService" binpath= "%USERPROFILE%\crank-agent.exe --url http://*:5001 --service"
```

You also should add the `--dotnethome` and `--build-path` parameters, in order to reuse sdk, and have a dedicated workspace for building and compiling.

The windows service must run with an account having rights on all the folders.
You may also need to allow the exposed port on your Windows firewall.

## Removing the service

To delete the service, use these commands:

```
sc.exe stop "CrankAgentService"
sc.exe delete "CrankAgentService"
```
