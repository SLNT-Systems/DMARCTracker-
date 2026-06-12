# DMARCTracker

DMARCTracker is a small cross-platform .NET console application for processing DMARC aggregate reports into a reviewed sender registry and generating monthly compliance snapshots.

It is meant for the early DMARC monitoring phase, when you are trying to answer:

> Who is sending mail as my domain, have I reviewed that sender, and is it passing authentication?

The application keeps one durable sender registry instead of creating a separate review file every month. Monthly reports are generated from the registry and activity ledger when you ask for them.

## Why use this

DMARC aggregate reports are useful, but the raw XML is awkward to review by hand. A receiving mail system may send you a report showing that it received mail claiming to be from your domain. In that report:

- `org_name` is the organization that received and evaluated the message.
- `source_ip` is the mail server that delivered the message.
- SPF and DKIM results tell you whether that source authenticated correctly.
- The DMARC disposition tells you what action the receiver applied based on your published policy.

For a remote company, `source_ip` is normally not an employee's home IP. It is usually Google Workspace, Microsoft 365, Mailgun, Pipedrive, KnowBe4, Calendly, or another outbound mail service.

DMARCTracker helps you build a known sender list over time before moving from monitoring mode:

```text
p=none
```

toward stricter policies:

```text
p=quarantine
p=reject
```

## Current behavior

DMARCTracker uses two persistent CSV files:

1. A single all-time sender registry.
2. A monthly activity ledger used to generate compliance reports.

It does **not** create a separate monthly sender review file. That avoids reviewing the same good sender again every month.

## Review statuses

DMARCTracker uses these statuses:

| Status | Meaning |
|---|---|
| `pending` | New or unreviewed sender. |
| `approved` | Known legitimate sender. |
| `blocked` | Known bad or unauthorized sender. |
| `watch` | Possibly legitimate, but needs more observation. |
| `ignored` | Not important enough to review further. |

## Data files

DMARCTracker stores its CSV files in the configured data directory.

### `dmarc_senders.csv`

The all-time sender registry. One row represents one sending source IP across all processed reports.

```csv
source_ip,source_hostname,source_provider,approved_service,review_status,first_seen,last_seen,last_failure_seen,total_message_count,report_count,passing_message_count,failing_message_count,last_spf_result,last_dkim_result,last_disposition,last_reporting_org,notes
```

### `dmarc_monthly_activity.csv`

The monthly activity ledger. One row represents one sending source IP in one month.

```csv
year_month,source_ip,first_seen,last_seen,last_failure_seen,total_message_count,report_count,passing_message_count,failing_message_count,last_spf_result,last_dkim_result,last_disposition,last_reporting_org
```

### Generated compliance reports

Monthly compliance reports are generated on demand under:

```text
reports/
```

Example:

```text
reports/2026-06_compliance.csv
```

These files are snapshots. The source of truth remains `dmarc_senders.csv` and `dmarc_monthly_activity.csv`.

## Requirements

- .NET 10 SDK
- Windows, macOS, or Linux

The project targets:

```xml
<TargetFramework>net10.0</TargetFramework>
```

## Project structure

```text
DMARCTracker/
├── DMARCTracker.sln
├── README.md
├── .gitignore
└── src/
    └── DMARCTracker/
        ├── DMARCTracker.csproj
        └── Program.cs
```

The `.sln` file is optional. It is helpful for Visual Studio, Rider, and root-level `dotnet build`, but VS Code can work directly from the folder.

## Development in VS Code

Open the repository folder:

```bash
code .
```

Recommended VS Code extensions:

- C# Dev Kit
- C#

Build from the repository root:

```bash
dotnet build
```

Run from source:

```bash
dotnet run --project src/DMARCTracker -- help
```

You can also run against a report:

```bash
dotnet run --project src/DMARCTracker -- process "path/to/report.xml"
```

## Configuration

The first time you run the app, it prompts for a data directory. This is where the CSV files and generated reports are stored.

If the saved directory is missing or deleted, the app prompts for a new one.

Update the data directory manually:

```bash
DMARCTracker config
```

Short form:

```bash
DMARCTracker c
```

The config file is saved using the standard application data folder for your operating system.

Typical locations:

| OS | Config location |
|---|---|
| Windows | `%APPDATA%\DMARCTracker\config.json` |
| macOS | `~/Library/Application Support/DMARCTracker/config.json` |
| Linux | `~/.config/DMARCTracker/config.json` or the platform-resolved application data folder |

## Processing DMARC reports

Supported input formats:

- `.xml`
- `.gz`
- `.zip`

Compressed reports are extracted to a temporary folder, processed, and cleaned up.

Full command:

```bash
DMARCTracker process "path/to/report.xml"
```

Short command:

```bash
DMARCTracker p "path/to/report.xml.gz"
```

Shortest form:

```bash
DMARCTracker "path/to/report.zip"
```

If the report path is omitted, the app prompts for it.

### Processing logic

For each report:

1. Read the DMARC XML.
2. Determine the report month from `report_metadata/date_range/begin`.
3. Open or create `dmarc_senders.csv`.
4. Open or create `dmarc_monthly_activity.csv`.
5. For each `<record>`:
   - Check whether `source_ip` exists in the sender registry.
   - If new, perform a reverse DNS lookup.
   - Create the sender with `review_status=pending`.
   - Update all-time sender counts.
   - Update monthly activity counts for that source and month.
   - Update last observed SPF, DKIM, disposition, and reporting organization.
6. Save both CSV files.

## Reviewing senders

Review all senders with a specific status:

```bash
DMARCTracker review pending
```

Short form:

```bash
DMARCTracker r pending
```

Valid review statuses:

```text
pending
approved
blocked
watch
ignored
```

During review, each sender is shown one at a time.

Available actions:

```text
a = approved
b = blocked
w = watch
p = pending
i = ignored
s = skip
c = cancel
```

After choosing a status, you can optionally enter an approved service or note.

Example approved services:

```text
Google Workspace
Microsoft 365
Mailgun
Pipedrive
KnowBe4
Calendly
```

## Generating a monthly compliance report

Generate a report for a specific month:

```bash
DMARCTracker month 2026-06
```

Short form:

```bash
DMARCTracker m 2026-06
```

This creates:

```text
reports/2026-06_compliance.csv
```

The monthly compliance report includes only sources seen during that month, enriched with current review status, approved service, hostname, provider, and notes from the sender registry.

## Build and publish

### Windows

From PowerShell:

```powershell
dotnet build
dotnet publish .\src\DMARCTracker -c Release -o C:\Tools\DMARCTracker
```

Run the published app:

```powershell
C:\Tools\DMARCTracker\DMARCTracker.exe help
```

### macOS

From Terminal:

```bash
dotnet build
dotnet publish ./src/DMARCTracker -c Release -o ~/tools/DMARCTracker
```

Run the published app:

```bash
~/tools/DMARCTracker/DMARCTracker help
```

### Linux

From Terminal:

```bash
dotnet build
dotnet publish ./src/DMARCTracker -c Release -o ~/tools/DMARCTracker
```

Run the published app:

```bash
~/tools/DMARCTracker/DMARCTracker help
```

## Run from anywhere as `dt` or `dmrc`

You can make the tool available globally with a short command.

### Windows: add publish folder to PATH

Publish the app:

```powershell
dotnet publish .\src\DMARCTracker -c Release -o C:\Tools\DMARCTracker
```

Add this folder to your user `PATH`:

```text
C:\Tools\DMARCTracker
```

Then run from any folder:

```powershell
DMARCTracker r pending
```

### Windows: create `dt.cmd` and `dmrc.cmd`

Create a folder for command shims:

```text
C:\Tools\bin
```

Add `C:\Tools\bin` to your user `PATH`.

Create `C:\Tools\bin\dt.cmd`:

```bat
@echo off
"C:\Tools\DMARCTracker\DMARCTracker.exe" %*
```

Create `C:\Tools\bin\dmrc.cmd`:

```bat
@echo off
"C:\Tools\DMARCTracker\DMARCTracker.exe" %*
```

Then run:

```powershell
dt r pending
dmrc p "C:\Reports\google-report.xml.gz"
```

### Windows: PowerShell profile aliases

Open your PowerShell profile:

```powershell
notepad $PROFILE
```

Add:

```powershell
function dt { & "C:\Tools\DMARCTracker\DMARCTracker.exe" @args }
function dmrc { & "C:\Tools\DMARCTracker\DMARCTracker.exe" @args }
```

Restart PowerShell or reload the profile:

```powershell
. $PROFILE
```

### macOS: shell aliases

Publish the app:

```bash
dotnet publish ./src/DMARCTracker -c Release -o ~/tools/DMARCTracker
```

For zsh, edit `~/.zshrc`:

```bash
nano ~/.zshrc
```

Add:

```bash
alias dt="$HOME/tools/DMARCTracker/DMARCTracker"
alias dmrc="$HOME/tools/DMARCTracker/DMARCTracker"
```

Reload:

```bash
source ~/.zshrc
```

Run:

```bash
dt r pending
dmrc p ~/Downloads/report.xml.gz
```

### macOS: symlink into `/usr/local/bin`

```bash
sudo ln -sf "$HOME/tools/DMARCTracker/DMARCTracker" /usr/local/bin/dt
sudo ln -sf "$HOME/tools/DMARCTracker/DMARCTracker" /usr/local/bin/dmrc
```

Then run:

```bash
dt help
```

### Linux: shell aliases

Publish the app:

```bash
dotnet publish ./src/DMARCTracker -c Release -o ~/tools/DMARCTracker
```

For bash, edit `~/.bashrc`:

```bash
nano ~/.bashrc
```

Add:

```bash
alias dt="$HOME/tools/DMARCTracker/DMARCTracker"
alias dmrc="$HOME/tools/DMARCTracker/DMARCTracker"
```

Reload:

```bash
source ~/.bashrc
```

### Linux: symlink into `~/.local/bin`

Make sure `~/.local/bin` exists and is on your `PATH`:

```bash
mkdir -p ~/.local/bin
ln -sf "$HOME/tools/DMARCTracker/DMARCTracker" ~/.local/bin/dt
ln -sf "$HOME/tools/DMARCTracker/DMARCTracker" ~/.local/bin/dmrc
```

Then run:

```bash
dt help
```

## Suggested workflow

During the first week or two of DMARC monitoring:

```bash
dt p "path/to/google-report.xml.gz"
dt p "path/to/microsoft-report.zip"
dt r pending
dt m 2026-06
```

Approve obvious senders such as Google Workspace. Put uncertain services into `watch`. Leave anything you cannot identify as `pending` until confirmed.

Once legitimate senders are known and passing SPF or DKIM consistently, you will be in a better position to consider DMARC enforcement.

## Notes and limitations

- Reverse DNS is best effort. Some IPs will not have useful hostnames.
- Provider guessing is intentionally simple and should be expanded as needed.
- CSV is used deliberately so the data can be opened in Excel, Google Sheets, LibreOffice, or committed to a private repository.
- The app aggregates by source IP. It does not preserve every individual DMARC XML record.
- Monthly compliance reports are generated snapshots, not the canonical sender registry.
- DMARCTracker does not modify DNS records.

## Disclaimer

DMARCTracker is intended as a reporting and review aid. It does not make enforcement decisions, modify DNS records, or replace proper review of SPF, DKIM, and DMARC configurations.
