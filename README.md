# CSweet.TaxFilingService

**0.3.2 · Synthetic return simulator only. No IRS or state connection. Do not enter taxpayer data.**

A single operator can run this service on its own network. It needs no C-Sweet account, public callback, external tax provider, inference service or C-Sweet cloud connection. A client chooses a specific origin and operator ID. The service opens a local SQLite database. It accepts the structured numbers from TaxPrep review drafts and simulates an authority's acknowledgment. Simulation cannot become live filing through configuration.

The service advertises exact year and rules pairs. TaxEngine 0.2.2 verifies the 2025 federal and California numeric worksheets for supported personal and partnership cases, alongside the 2026 estimates. Jurisdictions in the service information are the union across editions. Check `Rules.SupportsJurisdiction` for an individual year. The 2025 numeric checks include guaranteed service payments and the total of other deductions. The annual tax statements for individual members stay with the local Finance client. The server cannot verify eligibility, original forms, supporting records or private interview answers. The CLI checks the edition before staging or approving. Receipt history remains available after rules change.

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

### Try a 2025 joint return

With the same local operator and CLI variables, stage the bundled synthetic household. The two roles review the federal amounts independently. Wait for the simulated federal acceptance before starting California.

```powershell
$sample = './examples/family-2025.txt'
$case = [guid]::NewGuid()
$request = [guid]::NewGuid()
$us = dotnet $client $origin ./private/stager.credential stage $case $request US $sample | ConvertFrom-Json
dotnet $client $origin ./private/filer.credential approve $us.id $sample
dotnet $client $origin ./private/spouse.credential approve $us.id $sample
dotnet $client $origin ./private/stager.credential status $us.id
```

After `SimulatedAccepted`, reuse the household case and supply a fresh request ID for the state worksheet.

```powershell
$stateRequest = [guid]::NewGuid()
$ca = dotnet $client $origin ./private/stager.credential stage $case $stateRequest CA $sample $us.id | ConvertFrom-Json
dotnet $client $origin ./private/filer.credential approve $ca.id $sample
dotnet $client $origin ./private/spouse.credential approve $ca.id $sample
dotnet $client $origin ./private/stager.credential status $ca.id
```

The sample shows a federal overpayment of $8,382 and a California overpayment of $1,800. The example sends no money and contacts no agency.

### Rehearse all six 2025 returns

Use only synthetic drafts. `check-linked` runs offline without credentials. It compares one joint household and up to four California operating LLCs with one selected member per LLC. For an ordinary share with no guaranteed payments, use the member’s confirmed earnings and zero guaranteed payments. The linked check does not add box 14A to the ordinary income. If an older draft lacks explicit zero values for boxes 4a and 4b, regenerate it in TaxPrep 0.45.1. Recheck the linked set and obtain new approvals after any change. For the tested case, take the three text files from the same 2025 Finance edition run with the linked Windows OCR test enabled. The following commands write a **new** plan. Run them once for this exercise.

```powershell
$plan = Join-Path $PacketDirectory2025 'simulation.json'
if (Test-Path $plan) { throw 'Resume with the existing plan.' }
@{
  batch = [guid]::NewGuid()
  household = 'forms-ocr-annual-household25.txt'
  partnerships = @(
    @{file='forms-ocr-annual-north25.txt'; member='alpha'; recipient='primary'}
    @{file='forms-ocr-annual-south25.txt'; member='alpha'; recipient='spouse'}
  )
} | ConvertTo-Json | Set-Content -LiteralPath $plan
$check = dotnet $client check-linked $plan | ConvertFrom-Json
if ($LASTEXITCODE -or $check.returnCount -ne 6) { throw 'Recheck the six source returns.' }
$digest = $check.digest
```

To repeat the exercise without guaranteed payments, use `forms-ordinary25.txt`, `forms-ordinary-north25.txt` and `forms-ordinary-south25.txt` in a separate folder. Keep the two member and recipient choices above. Verify six returns before staging.

TaxPrep 0.51.0 adds the confirmed LLC and filer order to the 2025 household draft when each filer uses a single linked Statement A. The client checks this order against Schedule E and the plan before staging any case. Existing drafts without this marker retain the earlier amount and recipient checks. A regenerated draft changes the digest. Keep any previous receipts and reconcile existing submissions before starting a new simulation.

Use plain text filenames beside the plan, in household Schedule E order. Keep the batch UUID, plan digest and original files for restart. The local digest covers the order, member and filer choices, batch and all three normalized texts. Only numeric packets and opaque IDs go to the service. Each stage or approval reads the files again. To continue after an interruption use the **saved** digest.

```powershell
$rows = dotnet $client $origin ./private/stager.credential stage-linked $plan $digest | ConvertFrom-Json
$rows | ForEach-Object { $_.source; $_.receipt }
# Choose one pending receipt after checking its source and jurisdiction.
$id = Read-Host 'Receipt ID to review'
dotnet $client $origin ./private/filer.credential approve-linked $id $plan $digest
# For a joint receipt the second reviewer also runs this with their own credential.
dotnet $client $origin ./private/spouse.credential approve-linked $id $plan $digest
```

Repeat the stage command to resume. It never approves a receipt. LLC 1 and LLC 2 follow plan order. Each California simulation requires the accepted US simulation of the same case. The household waits for both LLC pairs. Six different `SimulatedAccepted` receipts complete the exercise. A rejection, cancellation or expiry leaves dependent steps on hold. Check the ledger and resolve prior attempts before a corrected exercise. Never change a batch ID to bypass a lock.

Use the linked commands together. Standalone commands and the server cannot enforce this local cross-check. `CaliforniaMembers2025.Compare` checks positive ordinary income with or without guaranteed service payments, Schedule E, self-employment amounts, annual adjustments and the imported business rows of Form 8995. For a shared Schedule SE it checks code C and uses `MemberDeduction.Allocate` for each row. It cannot establish legal ownership, confirm the latest source documents, test rental eligibility or validate final agency submissions. Do not send any real data. To add another year, supply its reviewed projection and evidence in `LinkedPlan` and repeat the four `PhotoToLinkedLlcAndHouseholdReceipts` cases before enabling it.

## Build and test

To include the annual agent output in the release checks, pass the Finance test output directories as `-PacketDirectory2025` for 2025 and `-PacketDirectory` for 2026. The 2025 journeys script the vision response, run TaxPrep through the public chat callback and submit the actual numeric results to a temporary loopback service. They cover two LLCs, both K-1s on the household, two rentals, two children, replay after restart and cross-year rejection.

Use a .NET 10 SDK. The service and CLI need sibling checkouts named `CSweet.TaxEngine` and `CSweet.TaxFiling.Contracts`. The journey tests also need `CSweet.Agent.Finance.TaxPrep` version 0.45.1 and access to its SDK packages. Set the MSBuild property `TaxPrepRoot` for a different agent location.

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

