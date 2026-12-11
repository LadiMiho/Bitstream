# Bitstream.Api — Deployment Guide

This guide installs, upgrades and runs **Bitstream.Api**, the Bitstream Portal's integration host:
the interface CRM calls, and the background workers that send everything that leaves the portal.
It is written for the Windows/IIS administrator and the DBA. Its companion, *Bitstream.Web —
Deployment Guide*, covers the portal people sign in to and the creation of the database; a working
portal needs both. Every step has a script behind it in `deploy/` or `db/` (TR-ARC-08). The
examples use the production environment (`-Environment production`); for UAT use `uat`.

> **Bitstream.Api is not optional.** It is the only part of the system that sends messages to
> CRM, sends notification emails and raises security alerts. Without it the portal accepts
> requests and they stay in *Pending CRM Sync*.

## 1. What Bitstream.Api is

| Item | Detail |
| --- | --- |
| CRM inbound API | `POST /api/v1/tickets/{identifier}/events`: CRM reports ticket events (status changes, sales orders, line activation). Every call must carry the API key in the `X-Api-Key` header; without a configured key every call is refused (fails closed). OpenAPI description at `/openapi/v1.json`. |
| Outbox dispatcher | Every 5 seconds sends queued messages to CRM's SOAP endpoint (business partner, activation ticket, phone ticket, operator confirmation), up to 5 attempts in 30 minutes |
| Notification email dispatcher | Every 30 seconds sends queued notification emails through the email gateway |
| Security alerts | Every minute checks the audit log for unusual activity and alerts all administrators (bell and email) |
| Auto-confirmation sweep | Confirms complaint-ticket closures nobody answered within the configured working days |
| BI active-lines sync | Hourly; waits for the BI table structure (TRD 11.2) and logs an error until it is delivered — expected for now |
| Reachable from | **CRM's network only**, HTTPS on 443. No HTTP binding. |
| Talks to | SQL Server, CRM SOAP endpoint, email gateway |
| IIS site / pool | `BitstreamApi-PROD` (`deploy\environments\production.psd1`, `Sites.Api`) |
| Log files | `logs\bitstream-api-<yyyyMMdd>.log` and, when SOAP logging is on, `logs\crm-soap-<yyyyMMdd>.log`, in the site folder |

> **Exactly one running Bitstream.Api.** The background workers assume they are the only ones:
> two instances would send the same CRM message twice. Never run it on two servers or in a web
> garden (`maxProcesses` must stay 1), and never run the workers from Bitstream.Web.

It must also **keep running** with no incoming traffic: CRM calls rarely, but the workers must
poll all the time. That is why the pool is `AlwaysRunning`, the site has Preload enabled, and the
IIS *Application Initialization* feature is installed (section 4).

## 2. Before you start

### 2.1 Prerequisites

| Item | Requirement |
| --- | --- |
| Database | Created and at the build's schema version: *Bitstream.Web — Deployment Guide*, step 4.4 |
| Web server | Windows Server 2019 or later with IIS, including **Application Initialization**. May be the same server as Bitstream.Web. |
| .NET | .NET 10 Hosting Bundle |
| Deployment host | PowerShell 5.1 or later as administrator; the `SqlServer` module |
| Build machine | .NET 10 SDK |

### 2.2 Information to collect

| You need | Example | Used in |
| --- | --- | --- |
| CRM inbound API address | `https://crm-bitstream.one.al` | DNS, certificate, `production.psd1`, given to CRM |
| TLS certificate and its thumbprint | `A1B2…` | `production.psd1` |
| Service account | `CORP\svc_bitstream_prod` (may be the same as Bitstream.Web's) | `production.psd1` |
| CRM SOAP endpoint | `http://10.3.21.103:5040/integration/sap` | `appsettings.Production.json` |
| CRM inbound API key | Long random value (e.g. 48 characters), shared with CRM only | Secret `CrmInboundApiKey` |
| Email gateway address, sender, API key | `http://10.9.4.9:9941`, `no-reply@one.al` | `appsettings.Production.json`, secret |
| Portal address | `https://bitstream.one.al` | `PortalBaseUrl`, for links in emails |
| Data Protection certificate thumbprint | Same certificate as Bitstream.Web | `appsettings.Production.json` |

Generate the API key with, for example:

```powershell
$bytes = New-Object byte[] 36
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
[Convert]::ToBase64String($bytes)
```

### 2.3 Network

| From | To | Port | Why |
| --- | --- | --- | --- |
| CRM | Web server (Bitstream.Api) | 443 | CRM inbound API. Allow CRM's addresses only. |
| Web server | SQL Server | 1433 | Database |
| Web server | CRM SOAP endpoint | 5040 (example) | Outbound CRM messages |
| Web server | Email gateway | gateway port | Notification emails and security alerts |
| Monitoring | Web server | 443 | `/health/*` only |

## 3. Build the package

On the build machine, from the release commit on `main`:

```powershell
dotnet publish src\Bitstream.Api -c Release -o .\artifacts\api
```

Copy `artifacts\api` and the repository's `db\` and `deploy\` folders to the deployment host.

## 4. First-time installation

Run on the web server in PowerShell **as administrator**, from the `deploy` folder.

### 4.1 Install the prerequisites (once per server)

```powershell
.\Install-Prerequisites.ps1
```

Installs the IIS features **including Application Initialization**, and the .NET 10 Hosting
Bundle. Restart IIS (`iisreset`) or the server afterwards. If the server already hosts Bitstream.Web,
run it again anyway: it only adds what is missing.

### 4.2 Describe the site

Edit `deploy\environments\production.psd1`, section `Sites.Api`:

| Field | Set to |
| --- | --- |
| `Sites.Api.Bindings` | The CRM API host name and the real `CertificateThumbprint` (https only; do not add an http binding) |
| `Sites.Api.PhysicalPath`, `LogPath` | e.g. `D:\Sites\BitstreamApi-PROD`, `D:\Logs\BitstreamApi-PROD` |
| `Sites.Api.AppPoolIdentity` | The service account |
| `Database.*` | Already set for Bitstream.Web; `SchemaVersion` must match the build |

### 4.3 Create the IIS site

```powershell
.\New-BitstreamSite.ps1 -Environment production -Component Api
```

Creates the application pool (No Managed Code, **Start Mode `AlwaysRunning`**, **idle time-out 0**,
no timed recycle, the service account), the site with **Preload enabled**, the https binding and
the folder permissions. `web.config` already asks Application Initialization to call
`/health/live` at start-up and after every recycle, which starts the workers.

### 4.4 Check the database

```powershell
..\db\Get-SchemaStatus.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal -ExpectedVersion 23
```

Exit code 0 means the database matches the build. Otherwise create or upgrade it first (Bitstream.Web
guide, step 4.4); Bitstream.Api refuses to start against the wrong schema version.

### 4.5 Server settings: `appsettings.Production.json`

Create `appsettings.Production.json` in the site folder (`D:\Sites\BitstreamApi-PROD`). Every later
deployment keeps it. Template:

```json
{
  "ConnectionStrings": {
    "BitstreamDb": "Server=SQLPROD01;Database=BitstreamPortal;Trusted_Connection=True;Encrypt=True;TrustServerCertificate=False;MultipleActiveResultSets=True"
  },
  "DataProtection": {
    "CertificateThumbprint": "<thumbprint of the key-ring certificate, same as on Bitstream.Web>"
  },
  "Integration": {
    "Crm": {
      "Soap": { "Endpoint": "http://10.3.21.103:5040/integration/sap" }
    },
    "Email": {
      "BaseUrl": "http://10.9.4.9:9941",
      "Sender": "no-reply@one.al",
      "RedirectAllMailTo": "",
      "LogPayloads": false
    }
  },
  "Notifications": {
    "Email": { "PortalBaseUrl": "https://bitstream.one.al" }
  }
}
```

| Setting | Notes |
| --- | --- |
| `ConnectionStrings:BitstreamDb` | As for Bitstream.Web: the app pool identity is the SQL login, no password in the file |
| `DataProtection:CertificateThumbprint` | **Same certificate as Bitstream.Web**: the two sites share one key ring |
| `Integration:Crm:Soap:Endpoint` | CRM's SOAP workflow endpoint |
| `Integration:Email:BaseUrl`, `Sender` | The email gateway and the sender address |
| `Integration:Email:RedirectAllMailTo` | **Must be empty in production.** On test servers it sends every email to one mailbox. |
| `Integration:Email:LogPayloads` | `false` in production: payloads contain personal data |
| `Notifications:Email:PortalBaseUrl` | The portal's public address, for the *Open request* and *Open the alert* links in emails |

> **Same email wording on both sites.** If you customise `Notifications:Email` (format, templates),
> put the same values in Bitstream.Web's `appsettings.Production.json`.

Never put keys or passwords in this file; they go in step 4.6. Section 8 lists the settings you may
change later, including the security-alert thresholds.

### 4.6 Secrets

```powershell
.\Set-AppPoolSecrets.ps1 -Environment production -Component Api
```

Asks for the service account's password and each secret, and stores them as environment variables
of the application pool, never in a file. Leave a prompt blank to skip it.

| Secret | Bitstream.Api |
| --- | --- |
| `CrmInboundApiKey` | **Required.** The key CRM sends in `X-Api-Key`. Without it every CRM call gets 401. |
| `Integration__Email__ApiKey` | **Required.** The email gateway's key: notification emails and security alerts. |
| `CrmClientSecret` | Skip while CRM is SOAP (only for the provisional REST interface) |

Give CRM the inbound API address and the same `CrmInboundApiKey` through a secure channel (not
email). The Postman collection in `docs/integration/postman` and the CRM interface document
`docs/integration/Bitstream-CRM-Inbound-API.docx` describe the calls.

### 4.7 Deploy the application

```powershell
.\Deploy-Application.ps1 -Environment production -Component Api -PackagePath ..\artifacts\api
```

The script checks the schema version, takes the site offline (`app_offline.htm`), backs it up,
replaces the files (keeping `logs\` and `appsettings.Production.json`), brings it back, recycles
the pool and calls `/health/ready`. Note the backup folder it prints: it is your rollback.

## 5. Verify

| Check | How | Expected |
| --- | --- | --- |
| Health | `https://<crm-api>/health/ready` | 200 |
| Workers started | Newest `logs\bitstream-api-<date>.log` | `Outbox dispatcher started: polling every 00:00:05 …` and `Notification email dispatcher started: polling every 00:00:30.` |
| Keeps running | Recycle the pool (`Restart-WebAppPool BitstreamApi-PROD`), wait a minute without calling the site | A new *Outbox dispatcher started* line appears on its own |
| API protected | `POST https://<crm-api>/api/v1/tickets/TEST/events` without the key | 401 |
| API key works | Same call with the right `X-Api-Key` (Postman collection) | Not 401 (404 or 400 for a test identifier is fine) |
| Security alerts | The 401 call above with a **wrong** key, then wait up to two minutes | Every administrator gets a *Security alert: Calls to the CRM interface with a wrong API key* in the bell and by email |
| CRM outbound (needs Bitstream.Web) | Submit a test activation request on the portal | Leaves *Pending CRM Sync* within a minute; CRM shows the business partner and ticket |
| Notification email | A status change with email enabled | Email received; *Open request* opens the portal |
| No HTTP | `http://<crm-api>` | No answer (no http binding) |

The security-alert check also proves that alert emails reach the administrators. Mark that alert as
read in the bell afterwards.

## 6. Upgrade

1. Read the release notes; check whether the schema version changed and whether new settings or
   secrets are listed.
2. **Back up the database**, then upgrade it (Bitstream.Web guide, section 6, step 4).
3. Build the release (section 3).
4. Deploy Bitstream.Api first, then Bitstream.Web:

   ```powershell
   .\Deploy-Application.ps1 -Environment production -Component Api -PackagePath ..\artifacts\api
   ```

5. Verify (section 5: health, workers started, one CRM round trip).

Messages queued while the site is offline are not lost: they wait in the outbox and are sent when
the workers start again. CRM calls during the few seconds of the switch get 503; CRM retries them.
If `production.psd1` gained a secret for the Api pool, run `Set-AppPoolSecrets.ps1 -Component Api`
before step 4.

## 7. Rollback

1. Re-deploy the backup printed by `Deploy-Application.ps1`:

   ```powershell
   .\Deploy-Application.ps1 -Environment production -Component Api `
       -PackagePath D:\Sites\BitstreamApi-PROD_backup_<timestamp> -SkipSchemaCheck
   ```

2. Do **not** roll the database back; the previous build runs on the newer schema.
3. Restore a database backup only for data corruption, and only with the DBA.

## 8. Settings you may change later

All in the site's `appsettings.Production.json`, or as an application-pool environment variable
`BITSTREAM_<Section>__<Key>` (for example `BITSTREAM_Security__Alerts__RecordViews__Threshold`).
Recycle the pool after a change. Invalid values are refused at start-up, and the log names them.

### 8.1 Security alerts (`Security:Alerts`)

Each rule raises an alert when its `Threshold` is reached within its `Window`; afterwards the same
rule for the same user or address stays quiet for the `Cooldown`. Every rule has `Enabled`,
`Threshold` and `Window`.

| Rule | Default | Counts |
| --- | --- | --- |
| `FailedSignIns` | 20 in `00:10:00` | Failed sign-ins (wrong email, password or code) across all accounts |
| `FailedSignInAccountsPerIp` | 5 in `00:10:00` | Different accounts with a failed sign-in from one IP address |
| `Lockouts` | 3 in `00:10:00` | Accounts locked after failed attempts |
| `CrossIspAttempts` | 3 in `00:10:00` | One user's attempts to open other ISPs' records |
| `RecordViews` | 200 in `01:00:00` | Records opened by one user |
| `Exports` | 10 in `1.00:00:00` | Exports to Excel by one user |
| `RateLimited` | 5 in `00:10:00` | Minutes in which one user or address was refused with 429 |
| `InvalidCrmApiKey` | 1 in `00:10:00` | Minutes with a CRM call carrying a wrong key |

| Setting | Default | Notes |
| --- | --- | --- |
| `Security:Alerts:Enabled` | `true` | `false` switches all alerting off |
| `Security:Alerts:CheckInterval` | `00:01:00` | Between 10 seconds and 1 hour |
| `Security:Alerts:Cooldown` | `01:00:00` | Up to 7 days |
| `Security:Alerts:Email:Subject` / `Body` | built in | Placeholders `{RecipientName}`, `{Title}`, `{Description}`, `{Rule}`, `{Threshold}`, `{Window}`, `{DetectedAt}` |

Windows are written `hh:mm:ss` or `d.hh:mm:ss`, between 1 minute and 7 days. Example, raising the
record-view threshold:

```json
{ "Security": { "Alerts": { "RecordViews": { "Threshold": 400, "Window": "01:00:00" } } } }
```

### 8.2 Other settings

| Setting | Default | Notes |
| --- | --- | --- |
| `Integration:OutboxDispatcher:PollInterval` | `00:00:05` | How often queued CRM messages are sent |
| `Integration:OutboxDispatcher:MaxAttempts` | `5` | Then the message is dead-lettered and the request shows *Integration Failed* |
| `Integration:Crm:Timeout` | `00:00:30` | Per CRM call |
| `Integration:Crm:Soap:LogMessages` | off | On: every SOAP request and response in `logs\crm-soap-<date>.log`, for troubleshooting with the CRM team. Contains personal data; switch off afterwards. |
| `Notifications:Email:Enabled` | `true` | `false` stops all notification and alert emails (the bell still works) |
| `Notifications:Email:Format` | `Html` | `Html` or `Text` |
| `RateLimits:CrmInbound` | 200 per second | Calls CRM may make |
| `TicketClosure:AutoConfirmAfterWorkingDays` | `5` | Complaint-ticket auto-confirmation |
| `Logging:File:RetainedDays` | `14` | Days of log files kept |

## 9. Operations

| Topic | Where / what |
| --- | --- |
| Application log | `logs\bitstream-api-<date>.log`; security alerts are `warn` lines with event id 9100 (`SecurityAlert`) — forward them to the SIEM |
| CRM queue | `ops.IntegrationMessage` by `Status`: `Pending` should stay near zero; `DeadLettered` needs attention (the request shows *Integration Failed*; it can be retried from the portal) |
| Email queue | `ops.Notification` by `Status`: `Failed` means the gateway refused or was unreachable 5 times |
| Security alerts | Portal › Access Management › Audit Logs, action `Security.Alert.*`; each alert opens from the bell or the email link |
| Health | `/health/live` (process up), `/health/ready` (database, schema, integrations) |
| Rotating the CRM API key | Agree a time with CRM, run `Set-AppPoolSecrets.ps1 -Component Api` with the new key, recycle the pool, CRM switches at the same time |
| Rotating the email gateway key | `Set-AppPoolSecrets.ps1 -Component Api`, recycle the pool |
| TLS certificate renewal | Update the thumbprint in `production.psd1`, re-run `New-BitstreamSite.ps1 -Component Api` |
| Never in production | `Integration:Email:RedirectAllMailTo`, `LogPayloads = true`, a second Bitstream.Api instance, `ASPNETCORE_ENVIRONMENT=Development` |

## 10. Troubleshooting

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Requests stay in *Pending CRM Sync* | Workers not running: pool not `AlwaysRunning`, Preload off, Application Initialization missing, or the site stopped | Check the log for *Outbox dispatcher started*; re-run `New-BitstreamSite.ps1 -Component Api` and `Install-Prerequisites.ps1`; open `/health/live` once |
| Log shows `CREATE_CUSTOMER … failed (attempt n of 5)` | CRM SOAP endpoint unreachable or refusing | Check the endpoint and the firewall; switch on `Integration:Crm:Soap:LogMessages` and share `crm-soap-<date>.log` with CRM |
| CRM gets 401 | Wrong or missing `X-Api-Key`, or `CrmInboundApiKey` not set | `Set-AppPoolSecrets.ps1 -Component Api`; compare with CRM. Each wrong key also raises a security alert. |
| CRM gets 429 | More than 200 calls per second | Raise `RateLimits:CrmInbound`, or ask CRM to slow down |
| No emails | Gateway key or address wrong, `Notifications:Email:Enabled` false, or `RedirectAllMailTo` set | Check `ops.Notification.Status` and `LastError`, and the log |
| No security alerts | `Security:Alerts:Enabled` false, the rule disabled, or within its cooldown | Check the settings; alerts are in the audit log even when email fails |
| Too many security alerts | Threshold too low for normal use | Raise that rule's `Threshold` (section 8.1) |
| HTTP 500.30, site does not start | Schema mismatch or an invalid setting | Read the newest log; `Get-SchemaStatus.ps1`; fix the setting it names |
| Hourly error *BI active-lines reference table structure is not yet available* | The BI interface is not delivered yet (TRD 11.2) | Expected until BI provides it |

## 11. Quick reference

```powershell
# First time (elevated, from deploy\); database already created (Bitstream.Web guide 4.4)
.\Install-Prerequisites.ps1
.\New-BitstreamSite.ps1   -Environment production -Component Api
..\db\Get-SchemaStatus.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal -ExpectedVersion 23
# appsettings.Production.json in the site folder (4.5)
.\Set-AppPoolSecrets.ps1  -Environment production -Component Api
.\Deploy-Application.ps1  -Environment production -Component Api -PackagePath ..\artifacts\api
# Give CRM the address and the key; verify (section 5)

# Every upgrade: back up and upgrade the database, then Bitstream.Api, then Bitstream.Web
.\Deploy-Application.ps1  -Environment production -Component Api -PackagePath ..\artifacts\api
```
