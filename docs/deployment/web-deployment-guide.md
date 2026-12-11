# Bitstream.Web — Deployment Guide

This guide installs, upgrades and runs **Bitstream.Web**, the Bitstream Portal site that people
sign in to. It is written for the Windows/IIS administrator and the DBA. Its companion,
*Bitstream.Api — Deployment Guide*, covers the CRM interface and the background workers; a
working portal needs both. Every step has a script behind it in `deploy/` or `db/`; production is
never configured by hand (TR-ARC-08). The examples use the production environment
(`-Environment production`); for UAT use `uat`.

> **The portal runs as `Production`, never as `Development`.** In Development it applies the
> database scripts and seeds an administrator at start-up, which must never happen on its own on a
> server. `ASPNETCORE_ENVIRONMENT=Production` is set by the deployment scripts.

## 1. What Bitstream.Web is

| Item | Detail |
| --- | --- |
| What it does | The portal: sign-in with two-step verification, the screens (activation and post-activation requests, ISP and user administration, catalogue, notifications, audit log), and the JSON endpoints those screens call. It saves requests and queues the work for CRM; it never calls CRM itself. |
| Who uses it | ISP users, the service desk, auditors and administrators, in a browser |
| Reachable from | Users' networks, HTTPS on 443. Port 80 only redirects to HTTPS. |
| Talks to | SQL Server (`BitstreamPortal`). The email gateway only if the sign-in code is sent by email (`Security:TwoFactor:Channel = EmailOtp`). |
| Depends on | **Bitstream.Api** for everything that leaves the portal: CRM messages, notification emails and security alerts. Without it, requests stay in *Pending CRM Sync*. |
| IIS site / pool | `BitstreamPortal-PROD` (from `deploy\environments\production.psd1`, `Sites.Web`) |
| Log files | `logs\bitstream-web-<yyyyMMdd>.log` in the site folder, kept 14 days |

**Order, always:** database first, then the application. The portal checks the database schema
version at start-up and refuses to run against a schema it was not built for. When both sites are
upgraded, deploy Bitstream.Api first, then Bitstream.Web.

## 2. Before you start

### 2.1 Servers and software

| Item | Requirement |
| --- | --- |
| Web server | Windows Server 2019 or later with IIS. Bitstream.Web and Bitstream.Api may share one server. |
| .NET | .NET 10 Hosting Bundle (installed by `Install-Prerequisites.ps1`) |
| SQL Server | 2019 or later; daily full backups and log backups every 15 minutes (TR-NFR-08/09) |
| Deployment host | PowerShell 5.1 or later, run as administrator; the `SqlServer` module (`Install-Module SqlServer`) |
| Build machine | .NET 10 SDK; outbound access to GitHub the first time (Tailwind CLI download for the stylesheet) |

### 2.2 Information to collect

| You need | Example | Used in |
| --- | --- | --- |
| Portal address | `https://bitstream.one.al` | DNS, certificate, `production.psd1`, `PortalBaseUrl` |
| TLS certificate and its thumbprint | `A1B2…` | `production.psd1` |
| Service account (app pool identity) | `CORP\svc_bitstream_prod` | `production.psd1`, SQL login |
| SQL Server instance and database | `SQLPROD01`, `BitstreamPortal` | `production.psd1`, connection string |
| Data Protection certificate thumbprint | installed on the server, same as on Bitstream.Api | `appsettings.Production.json` |
| First administrator's email | `wholesale.admin@one.al` | step 4.8 |
| Email gateway address, sender, API key | `http://10.9.4.9:9941`, `no-reply@one.al` | Only with `EmailOtp`; `appsettings.Production.json`, secret |

### 2.3 Network

| From | To | Port | Why |
| --- | --- | --- | --- |
| Users | Web server | 443 (and 80, redirect only) | The portal |
| Web server | SQL Server | 1433 | Database |
| Web server | Email gateway | gateway port | Only with `EmailOtp` |

Nothing from outside needs to reach the portal's `/health/*` endpoints except monitoring; restrict
them with a firewall or IIS rule if possible.

## 3. Build the package

On the build machine, from the release commit on `main`:

```powershell
# Compiles the stylesheet (-p:BuildFrontend=true) and carries db\mssql with the package
dotnet publish src\Bitstream.Web -c Release -p:BuildFrontend=true -o .\artifacts\web

# Identity schema (users, roles, tokens) as a reviewable, idempotent SQL script for the DBA
cd src\Bitstream.Web
dotnet tool restore
dotnet dotnet-ef migrations script --idempotent --context BitstreamIdentityDbContext `
    --project ..\Bitstream.Infrastructure.Persistence --startup-project . `
    -o ..\..\artifacts\identity-schema.sql
cd ..\..
```

Copy `artifacts\` and the repository's `db\` and `deploy\` folders to the deployment host.

## 4. First-time installation

Run on the web server in PowerShell **as administrator**, from the `deploy` folder.

### 4.1 Install the prerequisites (once per server)

```powershell
.\Install-Prerequisites.ps1
```

Installs the IIS features and the .NET 10 Hosting Bundle. Restart IIS (`iisreset`) or the server
afterwards.

### 4.2 Describe the site

Edit `deploy\environments\production.psd1`, section `Sites.Web`, and the shared `Database`
section. Replace every example value:

| Field | Set to |
| --- | --- |
| `Sites.Web.Bindings` | The portal host name on both bindings; the real `CertificateThumbprint` on the https binding (replace `REPLACE_WITH_PROD_CERT_THUMBPRINT`) |
| `Sites.Web.PhysicalPath`, `LogPath` | Folders on the server, e.g. `D:\Sites\BitstreamPortal-PROD` |
| `Sites.Web.AppPoolIdentity`, `Database.AppUser` | The service account, e.g. `CORP\svc_bitstream_prod` |
| `Database.ServerInstance`, `Database.Name` | `SQLPROD01`, `BitstreamPortal` |
| `Database.SchemaVersion` | `23`, the `BitstreamDbContext.ExpectedSchemaVersion` of the build |

The file holds no secrets; commit your values so the environment can be rebuilt.

### 4.3 Create the IIS site

```powershell
.\New-BitstreamSite.ps1 -Environment production -Component Web
```

Creates the application pool (No Managed Code, `AlwaysRunning`, no idle time-out, no timed
recycle, the service account), the site with Preload enabled, the https and http bindings, and the
folder permissions: read and execute on the site, write on the log folder only.

### 4.4 Create the database (DBA)

The database is shared by both sites and is created once, here.

1. Create the empty database `BitstreamPortal` and a login for the service account (Windows login
   `CORP\svc_bitstream_prod`, or a SQL login).
2. Apply the identity schema produced in step 3, in SSMS or with `sqlcmd -I`:

   ```powershell
   sqlcmd -S SQLPROD01 -d BitstreamPortal -I -i ..\artifacts\identity-schema.sql
   ```

3. Apply all schema scripts and the service account's permissions:

   ```powershell
   ..\db\Deploy-Database.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal `
       -AppUser 'CORP\svc_bitstream_prod' -SchemaVersion 23
   ```

4. Check the result. Exit code 0 means the database matches the build:

   ```powershell
   ..\db\Get-SchemaStatus.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal -ExpectedVersion 23
   ```

> **`sqlcmd` needs `-I`.** Without it `sqlcmd` runs with `QUOTED_IDENTIFIER OFF` and statements on
> tables with filtered indexes fail. SSMS and `Invoke-Sqlcmd` (used by `Deploy-Database.ps1`) are
> correct by default.

The service account receives only what the application needs: read, insert and update on `sec`,
`portal` and `ops` (script 0008), the identity tables and the numbering procedure (0032). **No
DELETE on business data, no UPDATE on the audit log, no DDL.** Never make it `db_owner`. Script
0033 creates the export permissions and grants them to the four roles.

### 4.5 Server settings: `appsettings.Production.json`

Create `appsettings.Production.json` in the site folder (`D:\Sites\BitstreamPortal-PROD`). It holds
this server's non-secret settings and is kept by every later deployment. Template:

```json
{
  "ConnectionStrings": {
    "BitstreamDb": "Server=SQLPROD01;Database=BitstreamPortal;Trusted_Connection=True;Encrypt=True;TrustServerCertificate=False;MultipleActiveResultSets=True"
  },
  "DataProtection": {
    "CertificateThumbprint": "<thumbprint of the key-ring certificate, same as on Bitstream.Api>"
  },
  "Security": {
    "TwoFactor": { "Channel": "Totp" }
  },
  "Notifications": {
    "Email": { "PortalBaseUrl": "https://bitstream.one.al" }
  }
}
```

| Setting | Notes |
| --- | --- |
| `ConnectionStrings:BitstreamDb` | With `Trusted_Connection=True` the app pool identity is the SQL login and the file holds no password. `TrustServerCertificate=False` needs a SQL Server certificate the web server trusts; use `True` only while SQL Server has none. |
| `DataProtection:CertificateThumbprint` | Encrypts the key ring that protects sign-in cookies and authenticator keys. Install the certificate with its private key, readable by the service account. **The same certificate on both sites**: they share one key ring. |
| `Security:TwoFactor:Channel` | `Totp` (authenticator app, the default) or `EmailOtp` (code by email; then also set `Integration:Email` and the email key, step 4.6). |
| `Notifications:Email:PortalBaseUrl` | The portal's public address. Notification emails for status changes made on the portal are written here, so this is needed on Bitstream.Web as well as on Bitstream.Api. |

Never put keys or passwords in this file. Section 8 lists the settings you may want to change later.

> **Same email wording on both sites.** A notification email is written by whichever site saved the
> change. If you customise `Notifications:Email` (format, templates), put the same values in both
> sites' `appsettings.Production.json`.

### 4.6 Secrets

```powershell
.\Set-AppPoolSecrets.ps1 -Environment production -Component Web
```

Asks for the service account's password and each secret and stores them as environment variables
of the application pool, never in a file. Leave a prompt blank to skip it.

| Secret | Bitstream.Web |
| --- | --- |
| `CrmInboundApiKey` | Skip (Bitstream.Api only) |
| `Integration__Email__ApiKey` | Only with `Security:TwoFactor:Channel = EmailOtp`; otherwise skip |
| `CrmClientSecret` | Skip |

### 4.7 Deploy the application

```powershell
.\Deploy-Application.ps1 -Environment production -Component Web -PackagePath ..\artifacts\web
```

The script checks the schema version, takes the site offline (`app_offline.htm`, users see a short
maintenance page), backs the site up, replaces the files (keeping `logs\` and
`appsettings.Production.json`), brings the site back, recycles the pool and calls `/health/ready`.
Note the backup folder it prints: it is your rollback.

### 4.8 Create the first administrator

A new database has no users. Create the first administrator **once**, from an administrator's
workstation (not the production server), with the same release checkout and a DBA connection:

```powershell
# PowerShell, in the repository root of the release commit
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Database__DevelopmentAutoMigrate = 'true'
$env:ConnectionStrings__BitstreamDb = 'Server=SQLPROD01;Database=BitstreamPortal;Trusted_Connection=True;Encrypt=True;MultipleActiveResultSets=True'
$env:Development__AdminEmail = 'wholesale.admin@one.al'
$env:Development__AdminPassword = '<one-time password: 14+ characters with lower and upper case, digit and symbol>'
dotnet run --project src\Bitstream.Web
```

Wait for the log line `Development bootstrap: seeded administrator …`, stop it with Ctrl+C and close
the PowerShell window so the variables are gone. The run re-applies the schema scripts, which is
harmless (they are idempotent), and refuses to run if the checkout's scripts are older than the
database.

Sign in to the production portal with that account, scan the QR code with an authenticator app and
**change the password immediately** (user menu › Change password).

### 4.9 Configure the portal

Signed in as the administrator:

1. **Activation Requests › Packages & durations**: add the packages and contract durations (none
   are pre-loaded).
2. **Activation Requests › Package offers**: add each package and duration with its CRM code
   (CLASS_3), as agreed with the CRM team.
3. **Activations › Support classifications**: check the three-level list.
4. **Access Management › ISP Administration**: add the ISPs (ticket code = activation ID prefix).
5. **Access Management › User Administration**: add the users. Give every administrator a valid
   email address: security alerts are emailed to all administrators.
6. **Access Management › Notification settings**: choose which status changes notify whom.

## 5. Verify

| Check | How | Expected |
| --- | --- | --- |
| Schema | `Get-SchemaStatus.ps1 … -ExpectedVersion 23` | Exit code 0 |
| Health | `https://<portal>/health/ready` | 200 |
| HTTPS only | `http://<portal>` | Redirects to https |
| Start-up log | Newest `logs\bitstream-web-<date>.log` | No `fail:` lines; no `AllowInsecureHttp` warning |
| Sign-in | Administrator signs in with password and authenticator code | Dashboard |
| Session limit | Leave an administrator session idle for 16 minutes, then click | Back to sign-in (15 minutes for administrators, 30 for others) |
| End to end (needs Bitstream.Api) | Submit a test activation request for a test ISP | *Submitted*, then *Pending CRM Sync*, then *Waiting GIS Verification* within a minute |
| Export permission | Activation Requests as an ISP user | *Export to Excel* button present; the export holds only that ISP's requests |

Remove test data only with the DBA: production has no delete path.

## 6. Upgrade

1. Read the release notes; check whether `ExpectedSchemaVersion` changed (`db/README.md`) and
   whether new settings or secrets are listed.
2. **Back up the database** (full backup).
3. Build the release (section 3).
4. Database: `Deploy-Database.ps1 … -SchemaVersion <version>`, then `Get-SchemaStatus.ps1`. If the
   release changed the identity schema, apply the new `identity-schema.sql` first.
5. Deploy **Bitstream.Api** (its guide), then Bitstream.Web:

   ```powershell
   .\Deploy-Application.ps1 -Environment production -Component Web -PackagePath ..\artifacts\web
   ```

6. Verify (section 5: health, log, sign-in).

If `production.psd1` gained a secret for the Web pool, run `Set-AppPoolSecrets.ps1 -Component Web`
before step 5. Users see a maintenance page for the few seconds the site is replaced, and must
sign in again if the security settings changed.

> **A start-up check guards the security settings.** The portal refuses to start if
> `appsettings.Production.json` asks for less than the policy: a password shorter than 14
> characters or with fewer than 4 character types, an idle timeout above 30 minutes (15 for
> administrators), a session longer than 8 hours. Remove such overrides before upgrading.

## 7. Rollback

1. Re-deploy the backup printed by `Deploy-Application.ps1`:

   ```powershell
   .\Deploy-Application.ps1 -Environment production -Component Web `
       -PackagePath D:\Sites\BitstreamPortal-PROD_backup_<timestamp> -SkipSchemaCheck
   ```

2. Do **not** roll the database back. Scripts never drop or delete anything and each schema version
   stays compatible with the previous build, so the older portal runs on it.
3. Restore a database backup only for data corruption, and only with the DBA.

## 8. Settings you may change later

All in the site's `appsettings.Production.json`, or as an application-pool environment variable
`BITSTREAM_<Section>__<Key>` (for example `BITSTREAM_RateLimits__Administration__PermitLimit`).
Recycle the pool after a change. Values weaker than the security policy are refused at start-up.

| Setting | Default | Notes |
| --- | --- | --- |
| `Security:Session:IdleTimeout` | `00:30:00` | Operators; at most 30 minutes |
| `Security:Session:AdministratorIdleTimeout` | `00:15:00` | Administrators; at most 15 minutes |
| `Security:Session:AbsoluteTimeout` | `08:00:00` | From sign-in; at most 8 hours |
| `Security:PasswordPolicy:MinLength` / `MinCharacterClasses` | `14` / `4` | Can only be raised |
| `Security:PasswordPolicy:AdditionalDeniedPasswords` | `[]` | Extra passwords to refuse, e.g. the company name |
| `Security:Lockout:MaxFailedAttempts` | `5` | Account locked until an administrator unlocks it |
| `Security:TwoFactor:Channel` | `Totp` | `Totp` or `EmailOtp` |
| `RateLimits:Authentication` | 20 per 60 s | Sign-in calls, for the whole site |
| `RateLimits:Administration` | 60 per 60 s | Grids and administration calls, for the whole site; raise it if users see *429 Too Many Requests* |
| `Logging:File:RetainedDays` | `14` | Days of log files kept |

Request bodies over 5 MB are refused by IIS (`web.config`) and by the application; that limit is not
a setting.

## 9. Operations

| Topic | Where / what |
| --- | --- |
| Application log | `logs\bitstream-web-<date>.log` in the site folder |
| Audit log | Portal › Access Management › Audit Logs (search, open, export to Excel) |
| Security alerts | Raised by Bitstream.Api; administrators see them in the notification bell and by email |
| Health | `/health/live` (process up), `/health/ready` (database, schema) |
| Backups | Database full daily, log every 15 minutes. The key ring is in the database (`ops.DataProtectionKeys`); keep the Data Protection certificate, with private key, in the certificate backup. |
| TLS certificate renewal | Update the thumbprint in `production.psd1` and re-run `New-BitstreamSite.ps1 -Component Web` |
| Data Protection certificate renewal | Install the new certificate on both sites' server(s), update `appsettings.Production.json` on both; keep the old one installed until existing sessions have expired (8 hours) |
| Withdraw export from a role | DBA: delete the role's row for `activation.export`, `postactivation.export` or `audit.export` in `sec.RolePermission`; applies on the next request |
| Never in production | `db\maintenance\*.sql` (test-data clean-up), `Security:AllowInsecureHttp`, `ASPNETCORE_ENVIRONMENT=Development` |

## 10. Troubleshooting

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| HTTP 500.30, site does not start | Schema version mismatch, or a setting the start-up check refuses | Read the newest log in `logs\`; run `Get-SchemaStatus.ps1`; fix the setting it names |
| `SELECT permission was denied on the object 'Users'` | Script 0032 not applied | `Deploy-Database.ps1 … -AppUser …` |
| No *Export to Excel* button for anyone | Script 0033 not applied | `Deploy-Database.ps1`, then users reload the page |
| Requests stay in *Pending CRM Sync* | Bitstream.Api not running or CRM unreachable | See the Bitstream.Api guide |
| Everyone signed out, authenticator codes rejected after a server move | Data Protection certificate missing on the new server | Install the certificate; the keys are in `ops.DataProtectionKeys` |
| Users signed out sooner than expected | Idle timeout by role: 15 minutes for administrators, 30 for others; automatic list refreshes do not count as activity | Expected behaviour |
| 429 Too Many Requests | Site-wide rate limits | Raise `RateLimits:Administration` (section 8) |
| PUT or PATCH return 405 | IIS WebDAV | Removed in `web.config`; check a server-level WebDAV setting |
| 413 Payload Too Large | Request over 5 MB | Expected; the portal has no uploads |

## 11. Quick reference

```powershell
# First time (elevated, from deploy\)
.\Install-Prerequisites.ps1
.\New-BitstreamSite.ps1   -Environment production -Component Web
sqlcmd -S SQLPROD01 -d BitstreamPortal -I -i ..\artifacts\identity-schema.sql
..\db\Deploy-Database.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal -AppUser 'CORP\svc_bitstream_prod' -SchemaVersion 23
..\db\Get-SchemaStatus.ps1 -ServerInstance SQLPROD01 -Database BitstreamPortal -ExpectedVersion 23
# appsettings.Production.json in the site folder (4.5)
.\Set-AppPoolSecrets.ps1  -Environment production -Component Web
.\Deploy-Application.ps1  -Environment production -Component Web -PackagePath ..\artifacts\web
# First administrator (4.8), then configure the portal (4.9)

# Every upgrade: back up the database, deploy the database, Bitstream.Api, then:
.\Deploy-Application.ps1  -Environment production -Component Web -PackagePath ..\artifacts\web
```
