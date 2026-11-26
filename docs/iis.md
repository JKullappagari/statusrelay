# Running StatusRelay on IIS

StatusRelay checks providers in the background, so IIS must keep it running even when nobody is viewing the dashboard. By default IIS stops idle sites and recycles app pools, which pauses checking until the next visit.

## 1. Install prerequisites

- The **ASP.NET Core 10 Hosting Bundle** (from the .NET download page). Restart IIS afterwards: `iisreset`.
- The **Application Initialization** IIS feature (Server Manager, or `Install-WindowsFeature Web-AppInit`).

## 2. Publish

```powershell
dotnet publish src/StatusRelay.Web -c Release -o C:\inetpub\statusrelay
```

Copy `config/statusrelay.example.json` to `C:\inetpub\statusrelay\config\statusrelay.json` and edit it.

## 3. Create the site

1. Create an app pool, for example `StatusRelay`, with **.NET CLR version: No Managed Code**.
2. Create a site (or application) pointing at `C:\inetpub\statusrelay`, using that pool.
3. Give the app pool identity (`IIS AppPool\StatusRelay`) **Modify** rights on the `data` folder (create it if it is missing) and **Read** rights on `config`.

## 4. Keep it running

On the app pool, under **Advanced Settings**:

| Setting | Value |
|---|---|
| Start Mode | `AlwaysRunning` |
| Idle Time-out (minutes) | `0` |
| Regular Time Interval (minutes) | `0` (or schedule recycles for a quiet time) |

On the site, under **Advanced Settings**:

| Setting | Value |
|---|---|
| Preload Enabled | `True` |

The same with PowerShell:

```powershell
Import-Module WebAdministration
Set-ItemProperty IIS:\AppPools\StatusRelay -Name startMode -Value AlwaysRunning
Set-ItemProperty IIS:\AppPools\StatusRelay -Name processModel.idleTimeout -Value ([TimeSpan]::Zero)
Set-ItemProperty IIS:\AppPools\StatusRelay -Name recycling.periodicRestart.time -Value ([TimeSpan]::Zero)
Set-ItemProperty "IIS:\Sites\StatusRelay" -Name applicationDefaults.preloadEnabled -Value $true
```

## 5. Check it

Open `/health` on the site. It should report `Healthy` once the first sources have been checked.

Run a single app pool worker process (the default). Two workers would check every source twice.
