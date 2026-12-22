<p align="center">
  <img src="splunk/bambulab_app/static/appIcon_2x.png" width="72" alt="BambuLabExtractor logo">
</p>

<h1 align="center">BambuLabExtractor</h1>

<p align="center">Turn your Bambu Lab printer into a source of actionable Splunk telemetry.</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white" alt=".NET 8">
  <img src="https://img.shields.io/badge/Kubernetes-Helm-326CE5?logo=kubernetes&logoColor=white" alt="Kubernetes and Helm">
  <img src="https://img.shields.io/badge/Splunk-HEC-000000?logo=splunk&logoColor=white" alt="Splunk HEC">
  <img src="https://img.shields.io/badge/status-experimental-E9A23B" alt="Experimental">
</p>

BambuLabExtractor is a lightweight .NET 8 collector for Bambu Cloud printer status reports. It sends selected, structured events to the Splunk HTTP Event Collector (HEC) and includes a Splunk app for monitoring printers, reviewing print jobs and investigating what happened during a print.

Designed for continuous operation, it works across networks while keeping Bambu Cloud connectivity intact. The collector does not need the printer's local IP address or an inbound port.

> **Compatibility:** Developed and tested with the Bambu Lab X2D and AMS 2 Pro. Other cloud-connected models may expose similar fields. Compatibility with every model or firmware version is not guaranteed. This project is independent of Bambu Lab and uses an unofficial cloud protocol.

## Features

- Live printer status, progress, layer counts, remaining time and speed.
- Separate current and target temperatures for both X2D nozzles, bed and chamber.
- AMS inventory, material, color, reported remaining percentage, humidity and drying information.
- Live print jobs from the first observed active status, with progress, elapsed time, pauses and completion history.
- Dedicated reported filament-source changes, active-tool switches and raw extruder assignment transitions, captured before telemetry sampling.
- Job-level correlation and an interactive Splunk drilldown with a chronological status, HMS, filament and tool timeline.
- Persistent, configurable daily ingestion budget. Defaults to 250 decimal MB and supports a maximum of 300 MB per day.
- Periodic read-only status requests, a rate-limited silence watchdog, automatic MQTT reconnection, bounded in-memory processing and Kubernetes deployment with a persistent budget.
- Local exploration and replay tools for examining unfamiliar firmware messages without sending them to Splunk.

## Architecture

```mermaid
flowchart LR
    P["Printer + AMS"] <-->|"Existing cloud connection"| C["Bambu Cloud"]
    C -->|"MQTT over TLS"| E["BambuLabExtractor"]
    E -->|"Selected JSON events via HTTPS"| S["Splunk HEC"]
    S --> I["bambulab_data index"]
    E --- B[("SQLite daily budget")]
    I --> D["Splunk app"]
```

The collector subscribes to linked printer reports. It merges partial updates, emits changes and samples selected telemetry. Authentication and MQTT use Bambu Cloud. The collector never sends print-control commands. Since 0.3.2, the collector also sends a read-only `pushing.pushall` status request on connection and every five minutes by default. This is separate from the MQTT keepalive, which only checks broker connectivity. The request uses an unofficial protocol; behavior depends on firmware and cloud permissions. If all linked printers remain silent over two consecutive request intervals, the collector refreshes its MQTT subscription (at most once every 30 minutes from the silence watchdog). Offline printers do not require manual intervention; a single silent printer does not force a refresh while another printer is reporting. Requests and watchdog diagnostics are not forwarded to HEC; responses use the existing projection, sampling and budget rules. Set `BAMBU_SNAPSHOT_INTERVAL_SECONDS=0` or Helm `bambu.snapshotIntervalSeconds: 0` to restore passive collection and disable this watchdog. Supported positive intervals are 300–3600 seconds. The legacy `BAMBU_SNAPSHOT=1` / `bambu.requestSnapshot: true` only enables a rate-limited connect-time request when periodic requests are disabled.

## Quick start

### 1. Prepare Splunk

Install the included app in Splunk Enterprise. Package it locally from the repository root:

```bash
tar -C splunk -czf bambulab_app.tgz bambulab_app
```

In Splunk Web, open **Apps → Manage Apps → Install app from file**, select the archive and install it. For an existing installation, use the upgrade option and retain your local configuration. The app includes the default `bambulab_data` index, search-time JSON field extraction and Classic (Simple XML) dashboards. Review index retention and storage settings for your instance.

Enable HTTP Event Collector in **Settings → Data Inputs → HTTP Event Collector**, then create a token that permits writes to `bambulab_data`. Leave indexer acknowledgment disabled for this token. Keep the token private. The example HTTPS endpoint is `https://splunk.example.org:8088/services/collector/event`.

### 2. Sign in and test locally

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). Clone the repository and build from its root:

```bash
git clone https://github.com/ChrizziDerKek/BambuLabExtractor.git
cd BambuLabExtractor
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet run --project src -c Release --no-build -- login
```

Enter your Bambu account email, password and any requested verification code in the terminal. The access token is stored in `.bambu/cloud.token`. Your password is not stored.

For a new local budget, run `dotnet run --project src -c Release --no-build -- init` once. Set the HEC URL and verify connectivity using your token at the hidden prompt:

```bash
export SPLUNK_HEC_URL="https://splunk.example.org:8088/services/collector/event"
dotnet run --project src -c Release --no-build -- hec-test
```

On Windows Command Prompt use `set "SPLUNK_HEC_URL=https://splunk.example.org:8088/services/collector/event"` instead of `export`. Search for the test ID printed by the application in Splunk. For continuous local collection, set `SPLUNK_HEC_TOKEN_FILE` to a protected file containing only the HEC token, then run `dotnet run --project src -c Release --no-build -- collect`. Stop local collection before deploying another collector for the same printers.

### 3. Deploy to K3s

The included [deployment helper](scripts/deploy-k3s.sh) builds the image on the selected K3s node, imports it into containerd, reuses an existing Secret or creates one from token files, and installs or upgrades the Helm release. Docker, K3s, Helm and kubectl must be available on that node.

A typical deployment directory looks like this:

```text
/k3s/bambulab/
├── source/             # Git checkout
├── values.local.yaml   # local configuration
└── secrets/
    ├── cloud.token
    └── hec.token
```

If only a local build is needed, run the following commands on the K3s node. Use an account with the necessary Docker, containerd and Kubernetes access.

```bash
mkdir -p /k3s/bambulab
cd /k3s/bambulab
git clone https://github.com/ChrizziDerKek/BambuLabExtractor.git source
mkdir -m 700 secrets
cp source/examples/values.k3s.yaml values.local.yaml
```

Copy your saved `cloud.token` and HEC token file into `secrets/` over a secure connection. Set file permissions to 0600. Edit `values.local.yaml` to use your Splunk URL, preferred daily limit and time zone. Set `bambu.includeNames: true` only if you want project names indexed.

```bash
chmod 600 secrets/cloud.token secrets/hec.token
bash source/scripts/deploy-k3s.sh
```

The default namespace is `default`. The helper pins the pod to the node on which the image is imported. It generates a new image tag per build and preserves the release's persistent volume. Use `bash source/scripts/deploy-k3s.sh values.local.yaml my-namespace` for another namespace.

For subsequent updates, update the source checkout and rerun the helper from the same directory. It reuses the existing Secret. Deploy between prints to avoid interrupting an observation. For registry images, custom scheduling, storage, token renewal and manual Helm commands, see the [detailed Kubernetes guide](helm/BambuLabExtractor/README.md).

## Splunk dashboards

| Dashboard | Description |
| --- | --- |
| **Printer Overview** | Current printer status, tool temperatures, progress, AMS inventory and device health. |
| **Print Jobs** | A filterable, automatically refreshed table of running, completed and interrupted observations. Click any row to open its technical details. |
| **Print Job Details** | Temperatures, layers, progress, fans and AMS readings for the selected observation, plus an event timeline. |
| **Print History and Usage** | Historical completed-job outcomes, duration, pauses, HMS activity and actual licensed ingestion. |
| **Filament Overview** | Latest reported AMS inventory, RGB color chips, remaining percentage history and recorded filament selection time. |

The job details timeline distinguishes **reported AMS source changes**, **active tool switches**, **raw per-extruder assignment changes**, and **HMS additions and resolutions**. Older events are supported through a printer and time-window fallback. Their sampled tray changes are marked as inferred and may miss short transitions.

## Data model

Events are indexed under source `bambu-cloud` and a pseudonymous printer host. The original source reports are never forwarded wholesale.

| Sourcetype | Content |
| --- | --- |
| `bambu:telemetry` | Temperature, progress, layer, fan, speed, Wi-Fi and reported tray values |
| `bambu:status` | Printer state transitions |
| `bambu:ams` | AMS environment and slot inventory |
| `bambu:device` | Device configuration and firmware information |
| `bambu:error` | Current HMS and printer error codes, additions and resolutions |
| `bambu:filament` | Observed tray/source, active tool and per-tool assignment transitions |
| `bambu:job` | Observation start, occasional name update, completion/failure or interruption summary and job counters |
| `bambu:test` | Single synthetic HEC connectivity check |

A new observation has a random `job_id`. Related events carry that ID until the terminal report, including status, error and filament events. Since collector 0.3.1, the first active status also emits a `bambu:job` event with `job_event=start`; a subsequently reported name may emit `job_event=update`. A terminal FINISH or FAILED status emits `job_event=end` with the same ID and an outcome. These are append-only events; the Print Jobs dashboard consolidates them into one row per observation and reads the latest observed telemetry. It refreshes after 30 seconds; reload a live detail view to see newer data.

A reconnect closes the old observation with `job_event=interrupted` at its last observed timestamp when the next connection delivers a report. An active status ending without a terminal result is also marked interrupted. A new connection starts a fresh observation. Job state is not persisted across process restarts; an open observation with no recent data is labeled accordingly after five minutes, or inferred to be interrupted when a newer observation is seen. This does not imply the physical print failed. There is no assumption that a partially observed print started when the collector connected. Legacy completion-only events and job-ID telemetry remain supported. Historical success rates and filament accounting exclude start, update and interruption events. A prolonged reporting gap cannot be backfilled by requesting a new snapshot: changes and exact completion times that were never reported are unknown.

Filament events distinguish initial observations, load/unload reports, selection of a different source (including a selection after an unload), active-tool switches and raw assignment changes. Conventional AMS tray numbers are displayed as unit/slot labels when applicable; 254 represents the reported external spool and 255 a missing tray selection in the commonly documented mapping. Per-extruder assignment words are retained as raw evidence because X2D routing needs further real-print validation. Target assignments do not prove a completed filament change. Slot material and color, when present, come from the last observed inventory. Filament consumption in grams cannot be inferred reliably from rounded spool percentages.

Example verification search:

```spl
index=bambulab_data source="bambu-cloud"
| stats count latest(_time) as last_seen by host sourcetype
| convert ctime(last_seen)
```

## Troubleshooting stale printer status

The status request log confirms that a request was published, not that the printer received it. A healthy MQTT socket alone does not imply fresh telemetry. During an active print, leave Bambu Handy and Studio closed and check that reports continue to arrive. For Kubernetes, inspect `kubectl logs -n default deployment/bambulab-extractor --since=30m --timestamps`. If every request interval is silent, check printer/cloud connectivity and HEC delivery errors. A disconnected or powered-off printer is expected to be silent. The collector continues running and retries automatically. Do not treat the last displayed state as current if the last report is stale.

## Ingestion budget and sampling

Splunk Free has a shared daily licensing quota. The extractor reserves the serialized HEC envelope size plus 128 bytes before every delivery attempt. This conservative local estimate is persisted in SQLite and does not account for other inputs. A small portion is reserved for priority events (status, error, job and filament).

Incoming telemetry is sampled approximately every 10 seconds during an observed print, every 15 seconds for five minutes after a recorded completion/failure, and every five minutes at rest, when reports arrive. State changes trigger immediate telemetry samples. Filament-source, active-tool, and assignment transitions are emitted on changed incoming reports rather than waiting for the telemetry interval.

A previous X2D test indexed approximately 54 kB over 25.5 minutes. An offline estimate for 24 hours of printing is available with `dotnet run --project src -c Release -- demo`. Real volume depends on printer activity, firmware and network retries. Check actual licensed bytes using:

```spl
index=_internal source=*license_usage.log* type=Usage idx=bambulab_data
| timechart span=1d sum(b) as bytes
| eval MB=round(bytes/1000000,4)
| fields _time MB
```

## Commands

| Command | Purpose |
| --- | --- |
| `login` | Interactively obtain and save a cloud session |
| `init` | Initialize a new local budget once |
| `budget` | Inspect current reserved bytes |
| `hec-test` | Send one synthetic event to Splunk |
| `collect` | Run continuously and send projected events to Splunk |
| `explore [minutes] [--raw]` | Inspect incoming fields and projected events locally |
| `replay <file.ndjson>` | Project a local raw capture offline |
| `demo` | Estimate daily ingestion using synthetic data |

Use `dotnet run --project src -- <command>` from the repository root. See `help` for command syntax.

## Continuous operation and security

- Kubernetes restarts terminated containers. MQTT disconnects trigger reconnect attempts and a new observation, with the old observation closed at its last known timestamp on the next received report. A hard process restart cannot guarantee a terminal event. Turning the printer off does not require the collector to stop; it waits for incoming reports. The last seen timestamp is not an online guarantee.
- If the cloud session expires or is revoked, run `login` again, update the Secret and restart the deployment. Interactive authentication is supported. Automatic token renewal is not implemented.
- Data missed while disconnected, or events dropped after failed HEC delivery or budget exhaustion, cannot be recovered automatically.
- Keep cloud and HEC tokens private. Do not commit `.bambu/`, `secrets/`, local values, or raw captures. Client-side password storage is not required.
- HTTPS certificate verification is enabled by default. Configure a trusted server certificate for Splunk HEC. `splunk.skipTlsVerify: true` disables HEC server authentication and can expose the token and data to interception; it is intended only for explicitly accepted test or private environments.
- Print names are opt-in. Server-side raw printer serials, passwords, cloud tokens and camera credentials are excluded from projected events.
- Firmware and unofficial cloud protocol changes can affect compatibility. Filament transitions are observations of reported state; they are not direct physical sensor measurements.

## Repository layout

```text
src/                          .NET 8 collector
helm/BambuLabExtractor/        Helm chart and detailed deployment guide
examples/                     Example local settings
scripts/deploy-k3s.sh          Local-image build and deployment helper
splunk/bambulab_app/            Installable Splunk app and dashboards
Dockerfile                     Multi-stage container build
```

Contributions and reports with sanitized examples of new fields are welcome. Never publish raw captures containing credentials or identifying information.
