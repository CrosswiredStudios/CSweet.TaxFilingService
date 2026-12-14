# CSweet.TaxFilingService

**0.1.0 · Synthetic return simulator only. No IRS or state connection. Do not enter taxpayer data.**

A single operator can run this service on its own network. It needs no C-Sweet account, public callback, external tax provider, inference service or C-Sweet cloud connection. A client chooses a specific origin and operator ID. The service opens a local SQLite database. It accepts the structured numbers from TaxPrep review drafts and simulates an authority's acknowledgment. Simulation cannot become live filing through configuration.

## Try the portable bundle

Use a private test machine with the .NET 10 ASP.NET Core runtime and PowerShell 7. From the extracted bundle, run the following in the first terminal. For local testing both server and client must opt in to literal loopback HTTP. Keep this setting off in network deployments.

```powershell
$server = './service/CSweet.TaxFilingService.dll'
dotnet $server init ./private
$env:Filing__Mode = 'SimulationOnly'
$env:Filing__Profile = (Resolve-Path ./private/operator.json).Path
$env:Filing__Database = Join-Path $PWD 'private/ledger.db'
$env:Filing__AllowLoopbackHttp = 'true'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5088'
dotnet $server
```

Keep each credential file private. Use separate custodians in a shared installation. For a local exercise only, open a second terminal in the same directory.

```powershell
$env:FILING_LOCAL_TEST = '1'
$origin = 'http://127.0.0.1:5088'
$client = './cli/CSweet.TaxFiling.Cli.dll'
$sample = './examples/wages.txt'
$case = [guid]::NewGuid()
$request = [guid]::NewGuid()
dotnet $client $origin ./private/stager.credential info
$receipt = dotnet $client $origin ./private/stager.credential stage $case $request US $sample | ConvertFrom-Json
$receipt
dotnet $client $origin ./private/filer.credential approve $receipt.id $sample
dotnet $client $origin ./private/stager.credential status $receipt.id
dotnet $client $origin ./private/stager.credential changes
```

Review the displayed synthetic numbers and type the exact challenge interactively. Check status again if the worker is still running. Expect `SimulatedAccepted` and a reference starting with `SIM-`. Stop the server with Ctrl+C. Resume with the same operator profile and database. Skip `init` on subsequent starts.

- The `stager` submits the simulation request and can cancel a pending request. It cannot approve. The `filer` must approve each submission. A joint 1040 also needs `spouse` approval from the separate credential. This exercise models consent only. No legal signature is collected.
- Persist a unique, stable case UUID for each household or business and request UUID per attempt. Replay those identifiers and unchanged data after a lost response. New attempts cannot displace an active or accepted submission in the same case, product, year and jurisdiction. Identical people in unrelated cases cannot be detected because the simulator has no taxpayer identities.
- For a state worksheet, use a synthetic draft that includes that state. First stage and obtain simulated acceptance of its US data. Use the same case, a new request, the state code in place of US, and the accepted federal submission ID after the filename. Approve the state separately. This dependency is a simulator policy. Actual state protocols differ.
- Use `cancel ID` before final approval. With `Filing__SimulateRejection=true` the simulated authority rejects new sends. Correct the draft and stage with a fresh request ID. Prior approvals do not transfer.
- `changes [cursor]` reads up to 50 events for one account. Persist the cursor after processing. Re-read the current record before acting. If recovery exhausts its five attempts, the filer can use `reconcile ID` to look up a late acknowledgment. Unknown results stay locked. Never change a case ID or edit the ledger to override a lock.

## Build and test

Use a .NET 10 SDK. The service and CLI need sibling checkouts named `CSweet.TaxEngine` and `CSweet.TaxFiling.Contracts`. The journey tests also need `CSweet.Agent.Finance.TaxPrep` version 0.12.0 and access to its SDK packages. Set the MSBuild property `TaxPrepRoot` for a different agent location.

```powershell
dotnet build CSweet.TaxFilingService.slnx -c Release
dotnet test CSweet.TaxFilingService.slnx -c Release
dotnet test tests/Filing.Journey.Tests -c Release --filter Category=AgentHarness
./scripts/Test-Release.ps1
./scripts/Build-Bundle.ps1
```

The release script uses a new package cache and compares actual package bytes. Supply `-PacketDirectory` from the Finance annual release run for the extra eleven independent projection checks. `Build-Bundle.ps1` produces an unsigned local evaluation bundle. No publishing or installation is involved.

## Self-host with Docker Compose

From the service repository build the Linux x64 image. Docker Compose and .NET 10 are required to build. Only Docker Compose and the local image are needed on the operator host.

```powershell
./scripts/Build-Image.ps1
./scripts/Test-Container.ps1
```

The smoke test uses Python 3 and a temporary certificate and removes its isolated stack. To run your own instance, initialize a private profile with the server's `init` command. Set `FILING_SECRETS` to a dedicated directory containing only `operator.json`, a valid TLS certificate chain in `server.crt` and its PEM private key `server.key`. The container user must be able to read these files. Keep credentials outside this directory. Run `docker compose up -d`. Clients use a trusted HTTPS origin matching the certificate. The default bind is loopback on port 8443. Use `FILING_BIND` and `FILING_PORT` for an explicit private-network address. The server terminates TLS directly.

The container runs without root privileges with a read-only filesystem and a persistent local volume at `/data`. Use one service replica per database. Preserve the volume across restarts with `docker compose down` and `docker compose up -d`. Keep its backups, file permissions and operator profile under the operator's control.

## Account administration

```powershell
dotnet $server enroll ./private/operator.json ./new-account
dotnet $server rotate ./new-account/operator.json $accountGuid ./rotated
```

Each command emits three new credentials and a replacement operator profile in an unused directory. Use the latest profile as input. Compare the account UUIDs privately, securely distribute only the appropriate client files, replace the **server** profile and restart. The old account keys stop working after rotation and restart. Rotate only for the same authorized people. Resolve or cancel pending approvals before changing account membership. The operator should never receive a taxpayer's agency login or production certificate through these commands.

See [operations and limits](docs/operations.md) before exposing any endpoint. The simulator has no authorization to transmit returns.

