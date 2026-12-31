# Deploying HMIS on the hospital network

Two scripts:

| Script | Where it runs | What it does |
| --- | --- | --- |
| `deploy\publish.ps1` | development PC | Builds a release package `deploy\releases\HMIS-<date>-<time>.zip`: the API, the screens and the database scripts |
| `install.ps1` (inside each release) | server, as Administrator | First time: sets up IIS, the firewall, settings and the SQL login. Every time: backs up, runs new database scripts, copies the new version |

The server can be the development PC itself (for a first internal trial) or a separate Windows Server.

## One-time preparation on the server

1. **SQL Server** (2019 or later; Express is fine for a trial) with the `CHIRAYU` database.
   On a separate server, restore a backup of CHIRAYU from the development PC (SSMS > Databases > Restore).
2. **sqlcmd**: comes with SQL Server. If `sqlcmd` doesn't run in PowerShell, install "sqlcmd" from Microsoft.
3. **.NET 10 Hosting Bundle**: https://dotnet.microsoft.com/download/dotnet/10.0, Runtime section, Windows, "Hosting Bundle". Install it, then run `iisreset`.
   (IIS itself is switched on by install.ps1.)

## Updating the server from GitHub in one click

Once, on the server (needs Git for Windows, https://git-scm.com/download/win):

```powershell
git clone https://github.com/dtalukdar123/chirayu.git "D:\HMIS JECRC\hmis-git"
```

Sign in to GitHub when asked. After that, to update: double-click **`Update-HMIS.bat`** in `D:\HMIS JECRC\hmis-git`.
It asks for Administrator rights, runs `git pull` for the newest code, then `Deploy-HMIS.bat` (build, backups, database scripts, install).
The settings and keys in `C:\HMIS\config` are kept.

## Every release

On the development PC, in PowerShell:

```powershell
cd "D:\HMIS JECRC\hmis"
powershell -ExecutionPolicy Bypass -File .\deploy\publish.ps1
```

Copy the zip to the server (skip if it is the same PC), unzip it, then in PowerShell **as Administrator**:

```powershell
cd C:\path\to\HMIS-20261021-1530
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Common options: `-Port 5000 -HttpsPort 5001` (other ports; later runs keep them, and moving the site closes the old ports in the firewall), `-Port 8080` (if port 80 is taken), `-SqlServer ".\SQLEXPRESS"`, `-Database CHIRAYU`.

## The secure address (https)

Browsers open the **camera** (patient photo at registration) only on an `https://` address, or on the server itself. So for front-office PCs, turn on https once (later releases keep it):

| Situation | Add to the install command |
| --- | --- |
| IT gives you a certificate for the server (best: PCs on the domain already trust it) | `-CertThumbprint <thumbprint>` — import the .pfx into the server's *Local Computer > Personal* store first |
| No certificate from IT | `-SelfSignedCert` (add other names or IPs users type with `-HostNames hmis.jecrc.local,172.16.126.10`) |

With `-SelfSignedCert` the script makes a certificate for the server's name and IP addresses (valid 3 years) and saves its public part as `C:\HMIS\config\HMIS-certificate.cer`. Every PC must trust it once, or browsers show "Not secure":

- **By Group Policy (IT, all PCs at once):** Computer Configuration > Policies > Windows Settings > Security Settings > Public Key Policies > *Trusted Root Certification Authorities* > Import.
- **On one PC:** double-click `HMIS-certificate.cer` > Install Certificate > *Local Machine* > *Place all certificates in the following store* > *Trusted Root Certification Authorities* > Finish. Then restart the browser.

Once https is on, `http://` addresses forward to `https://` by themselves (on the server itself http keeps working). Use `-HttpsPort 8443` if 443 is taken, and `-NewCertificate` to replace a self-signed certificate (then install the new .cer on the PCs again).

## First time on the development PC (172.16.126.10)

You have been running the API from Visual Studio and keeping CHIRAYU up to date by hand in SSMS, so:

1. Install the .NET 10 Hosting Bundle (see above), then `iisreset`.
2. Make the package: `powershell -ExecutionPolicy Bypass -File .\deploy\publish.ps1`
3. In PowerShell **as Administrator**, from the release folder it prints:
   `powershell -ExecutionPolicy Bypass -File .\install.ps1 -BaselineUpTo 22 -SelfSignedCert`
   (`-BaselineUpTo 22` because you have run everything up to `022_organisation.sql` yourself; use the number of the last one you ran.)
4. Stop the copy running from Visual Studio when you are not developing, so users don't open the old address (`:5000`).
5. Users now open `https://172.16.126.10/` (or `https://<PC name>/`).

**First run on a database you have been updating by hand in SSMS:** add `-BaselineUpTo N` once, where N is the number of the last script you ran (for example `-BaselineUpTo 22` if you have run everything up to `022_organisation.sql`).
The script then only records them as applied. Later releases run the new scripts (019, 020, ...) automatically, after taking a database backup, so you no longer run them by hand on the server.

When it finishes it prints the address to give users, e.g. `http://192.168.1.20/` or `http://HMIS-SERVER/`.

## Where things are on the server

| Path | What |
| --- | --- |
| `C:\HMIS\app` | the running application (do not edit here; it is replaced on each release) |
| `C:\HMIS\config\appsettings.Production.json` | connection string, secret keys and the https port. Only Administrators and the app can read it. **Keep a copy in a safe place.** |
| `C:\HMIS\config\HMIS-certificate.cer` | (with `-SelfSignedCert`) the public part of the certificate, for the PCs to trust |
| `C:\HMIS\backups` | the previous 10 versions of the app (zip) |
| SQL Server backup folder | a copy-only database backup before each release (last 5 kept) |
| `C:\HMIS\logs` | start-up error logs |

## Going back to the previous version

Stop the site in IIS Manager, unzip the newest `C:\HMIS\backups\app-*.zip` over `C:\HMIS\app`, then start the site.
If a database script was the problem, restore the database backup made just before the release.

## If the site shows an error

- **HTTP Error 500.19 or 500.30**: the Hosting Bundle is missing, or the API could not start. Look at the newest `C:\HMIS\logs\stdout_*.log`.
- **"Cannot open database" / login failed**: the app signs in to SQL Server as `IIS AppPool\HMIS`. install.ps1 creates that login; run it again if the database was restored later.
- **Saving or deleting fails with error 405**: the WebDAV feature of IIS is blocking PUT / DELETE. The app's `web.config` removes it; if the error stays, remove "WebDAV Publishing" in Windows Features (Internet Information Services > World Wide Web Services > Common HTTP Features).
- **Run it as its own IIS site** (install.ps1 does this), not as a sub-folder of "Default Web Site": the screens expect the app at the root of the address.
- **"Your connection is not private" / "Not secure"**: that PC does not trust the certificate yet. Install `HMIS-certificate.cer` on it (see *The secure address*), or open the address typed exactly as one of the names in the certificate.
- **The camera button says it works only on the secure address**: the PC opened `http://`; open `https://` instead.
- **Other PCs cannot open it**: check the server's own firewall (install.ps1 opens the port for domain and private networks) and that the PCs use the server's IP or name.
