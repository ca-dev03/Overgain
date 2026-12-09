# Update server

A Cloudflare Worker that serves the update manifest and counts update checks.

## Release a new version

1. Raise `<Version>` in `src/Overgain.csproj` and run `.\build-setup.ps1`. It writes
   `dist\OvergainSetup.exe` and `dist\latest.json` (version, download URL, SHA-256).
2. Upload `OvergainSetup.exe` to the GitHub release for that version (tag `v<version>`).
3. Paste `dist\latest.json` into `LATEST` in `wrangler.toml` and run `npx wrangler deploy`
   in this folder. Running apps see the new version at their next daily check.

The app reads the manifest from `Updater.ManifestUrl` (`src/Updater.cs`); set it to
`https://<your worker or route>/overgain/latest.json` before the first public release.

## Usage numbers

Each check writes one data point with the app version. Daily check-ins by version
(Analytics Engine SQL API; samples are weighted by `_sample_interval`):

```sql
SELECT toStartOfDay(timestamp) AS day, blob1 AS version, SUM(_sample_interval) AS checks
FROM overgain_checks
WHERE timestamp > NOW() - INTERVAL '30' DAY
GROUP BY day, version
ORDER BY day
```

An app checks at most once a day, so checks per day ≈ people who used the app that day
(someone on two PCs counts twice). Data points are kept for three months.

Download counts come from GitHub: each release asset reports its `download_count` in the
GitHub API (`/repos/<owner>/<repo>/releases`).
