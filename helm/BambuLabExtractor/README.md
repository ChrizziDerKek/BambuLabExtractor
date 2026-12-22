# Install BambuLabExtractor with Helm

The collector reads printer status reports from Bambu Cloud and sends selected events to Splunk HEC. The pod needs outbound access to Bambu over HTTPS and MQTT/TLS (TCP ports 443 and 8883) and to the HEC endpoint. It needs no inbound port or direct route to the printer.

Run the Bash examples from the project directory containing the Dockerfile. They use the `default` namespace and the `bambulab-extractor` release. Check your active Kubernetes context first. The Splunk index must already exist, and the HEC token must allow writes to it. By default, the image must trust the certificate used by the HTTPS endpoint.

## Fast path — local K3s build and deployment

From your deployment directory, clone or update the repository in a source subdirectory. Copy `source/examples/values.k3s.yaml` to `values.local.yaml`, edit the HEC URL and place the two tokens in a private `secrets/` directory. Run:

```bash
bash source/scripts/deploy-k3s.sh
```

The helper builds and imports the image on the current node, selects that node using its hostname label, assigns a new image tag and runs Helm. It uses namespace `default` unless a second argument supplies another namespace. It reuses an existing Secret and keeps the existing PVC and time zone. Use `BAMBU_K3S_NODE` if the OS hostname differs from the Kubernetes node name. Run on the selected node with access to Docker, K3s, kubectl and Helm. For a different existing Secret or release name, set `BAMBU_SECRET` or `BAMBU_RELEASE` explicitly. The helper is meant for local images; use the manual commands below for registry-based deployments.

Run upgrades between prints. Use a copy of your existing values when upgrading, especially if it specifies a persistent volume claim or a different budget time zone. The helper does not rotate existing credentials.

## 1. Prepare the image manually

On a single K3s node with Docker, you can import the image locally.

```bash
docker build -t bambulab-extractor:0.3.2 .
docker image save bambulab-extractor:0.3.2 | sudo k3s ctr images import -
```

With the default `image.pullPolicy=Never`, the image must be available on every eligible node. To use a registry, build and push the image to your own repository. Add `--set-string image.repository=registry.example.org/team/bambulab-extractor --set image.pullPolicy=IfNotPresent` to the installation command. If needed, use `--set 'imagePullSecrets[0].name=regcred'` to reference an existing registry Secret. Give each new build a new tag and set `image.tag`. If you leave the tag empty, the chart uses its `appVersion`. For a multi-node local-image installation, use `nodeSelector.kubernetes.io/hostname` in your local values to pin the pod to the node with the imported image, or import the image on each eligible node.

## 2. Store the Bambu session and HEC token

Use the .NET 8 SDK to sign in locally. Enter your email, password and any requested verification code in the terminal. The collector in the cluster uses only the saved session and the HEC token. The following commands store both files locally under `.bambu/`. Keep them private.

```bash
umask 077
dotnet restore --locked-mode
BAMBU_DATA_DIR="$PWD/.bambu" dotnet run --project src -c Release --no-restore -- login
read -r -s -p "Enter the Splunk HEC token  " hec_token
printf '\n'
printf '%s' "$hec_token" > .bambu/hec.token
unset hec_token
```

If the namespace is missing, create it with `kubectl create namespace default`. The Secret must be in the same namespace as the release. If you already have a suitable Secret, skip this step and set `existingSecret` to its name.

```bash
kubectl -n default create secret generic bambu-tokens \
  --from-file=cloud.token=.bambu/cloud.token \
  --from-file=hec.token=.bambu/hec.token \
  --dry-run=client -o yaml | kubectl apply --server-side -f -
```

Only the collector mounts the two keys. Helm values contain only the Secret name. To renew a session, sign in again and repeat the command that applies the Secret. Then restart the collector with `kubectl -n default rollout restart deployment/bambulab-extractor`.

## 3. Install or upgrade

**Reuse an existing budget** — If the previous manifests are already running, stop the old collector first. Add `--set-string persistence.existingClaim=bambu-budget` to the Helm command below and keep the original time zone so the new pod uses the same counter. First verify that the claim is in the correct namespace and contains the database.

Replace the example URL with your Splunk endpoint and set the time zone to match your Splunk instance before initializing the database. To use the packaged chart, replace `./helm/BambuLabExtractor` with `./bambulab-extractor-0.3.2.tgz`.

```bash
helm upgrade --install bambulab-extractor ./helm/BambuLabExtractor \
  --namespace default \
  --set-string splunk.hecUrl=https://splunk.example.org:8088/services/collector/event \
  --set-string budget.dayZone=UTC \
  --wait --timeout 3m
```

Supply your custom values on each upgrade or keep them in a local file and use `-f values.local.yaml`. See `values.yaml` for all defaults.

| Helm value | Default | Description |
| --- | --- | --- |
| `budget.dailyMB` | `250` | 1 to 300 decimal MB per day across all printers. Before each send attempt, the collector reserves the size of the HEC JSON payload plus 128 bytes. This estimate excludes other Splunk data sources. |
| `budget.dayZone` | `UTC` | Time zone of the Splunk license day, such as `Europe/Berlin`. After initialization, the collector checks the stored time zone. |
| `splunk.index` | `bambulab_data` | Destination index for events. |
| `splunk.hecUrl` | `https://splunk:8088/services/collector/event` | HTTPS URL with the HEC event path. |
| `splunk.skipTlsVerify` | `false` | Explicitly disable certificate verification for HEC only. A trusted certificate is recommended. |
| `bambu.printer` | empty | All linked printers or a single alias shown at sign-in, such as `bbl-0123456789ab`. |
| `bambu.includeNames` | `false` | Include print job names in status and job events. |
| `bambu.requestSnapshot` | `false` | Legacy connect-only status request if periodic requests are disabled. |
| `bambu.snapshotIntervalSeconds` | `300` | Periodic read-only status requests (300–3600 seconds); 0 disables periodic requests and silence-triggered reconnects. |
| `nodeSelector` | `{}` | Optional node labels used to schedule the pod. For a locally imported image, select the node that holds it. |
| `existingSecret` | `bambu-tokens` | Name of the Secret containing `cloud.token` and `hec.token`. |
| `persistence.existingClaim` | empty | If set, the chart uses the existing claim and skips claim creation. |
| `persistence.size` | `1Gi` | Size of the new ReadWriteOnce volume for SQLite. |
| `persistence.storageClassName` | empty | Use the cluster default, specify a class such as `local-path` or set `-` for no StorageClass. |
| `persistence.keepOnUninstall` | `true` | Keep the claim created by the chart after uninstalling the release. |

## 4. Check the deployment

```bash
kubectl -n default logs deployment/bambulab-extractor -c init-budget
kubectl -n default logs deployment/bambulab-extractor -c collector --tail=50
kubectl -n default exec deployment/bambulab-extractor -c collector -- dotnet BambuLabExtractor.dll budget
```

The deployment uses one replica and the `Recreate` strategy. An init container creates the database on an empty volume and checks the existing database on subsequent starts. The init container stops if the marker file is present but the database is missing, or if the time zone differs. In that case, check the volume mount and backup. A new volume starts with an empty counter.

After uninstalling the release, you can reuse the claim retained by default in this example with `--set-string persistence.existingClaim=bambulab-extractor-budget`. Run only one collector per daily budget and keep the same claim.

## 5. Verify delivery to Splunk

Use an HTTPS HEC token that allows writes to the configured index. Leave indexer acknowledgment disabled for this token. The collector checks the HEC response code and does not poll acknowledgment IDs. Keep the token out of command history. Certificate verification is enabled by default. For a test with an untrusted HEC certificate, set `SPLUNK_HEC_SKIP_TLS_VERIFY=1` before running `hec-test`. The same setting applies to `collect`. It keeps HTTPS encryption but disables server authentication for HEC, allowing a network attacker to intercept the token and event data. It does not affect Bambu Cloud. In Kubernetes, the equivalent setting is `splunk.skipTlsVerify: true` in your Helm values. Prefer trusting the issuing CA for production.

To test HEC before installing the collector, run the following commands in Windows Command Prompt from the directory containing the built executable. Replace the example hostname. Run `init` only once for a fresh local budget. If a database exists, use `budget` to check it. The local database is separate from the Kubernetes volume.

```bat
set "SPLUNK_HEC_URL=https://splunk.example.org:8088/services/collector/event"
BambuLabExtractor.exe init
BambuLabExtractor.exe hec-test
```

The test uses `SPLUNK_HEC_TOKEN_FILE` or `SPLUNK_HEC_TOKEN` if configured. Otherwise, enter the token at the hidden prompt. It sends a single synthetic event with a random test ID, uses the budget, and never contacts Bambu. It does not retry. Run the exact search printed in the terminal to confirm indexing.

To test from an existing deployment with its own HEC Secret and budget, run the following command.

```bash
kubectl -n default exec deployment/bambulab-extractor -c collector -- dotnet BambuLabExtractor.dll hec-test
```

After starting `collect`, check the event counts for the default index in Splunk.

```spl
index=bambulab_data source="bambu-cloud" earliest=-30m
| stats count latest(_time) as last_seen by host sourcetype
| convert ctime(last_seen)
```

## 6. Interpret the events

- `bambu:job` records `job_event=start` when an active print is first observed, an optional name `update`, and `job_event=end` on FINISH or FAILED. All events use the same observation ID. Reconnection or a state ending without a confirmed outcome can emit `job_event=interrupted`. A connection that first sees a finished job generates no duplicate summary. The Print Jobs view consolidates the lifecycle; completed-job accounting excludes non-terminal and interrupted events.
- `observed_s` is elapsed time from the first observed active status, including pauses. `start_observed` means the collector saw a transition from IDLE, FINISH or FAILED into a new active state other than PAUSE. Check `first_state`, `first_progress_pct`, `first_layer`, `last_layer` and `total_layers` for context. Reconnecting starts a fresh observation; a previous interrupted observation ends at its last report. Job state remains in memory, so a process restart may leave an older incomplete observation in Splunk. `pause_count` includes an initial pause. `observed_pause_ms` counts only the part of each pause that was observed.
- `bambu:status` records state changes. `bambu:telemetry` includes both tools and, when available, `active_nozzle_c` and `active_nozzle_target_c` from the selected extruder. The generic `nozzle_c` value can describe a different tool during a switch. Status changes trigger an immediate sample. Incoming reports are sampled every 10 seconds during a print and before the first status, every 15 seconds for the first five minutes after a recorded completion or failure, then every five minutes at rest. The collector does not poll for extra data.
- `bambu:error` contains a snapshot of the active codes. Use `hms_added` and `hms_cleared` to track changes. The first observed list is marked by `hms_initial` and may include earlier warnings. The field `print_code_hex` helps match printer messages. Counting error events will also count changes and resolutions.
- `bambu:device` combines reported nozzle properties by numeric ID, plate material, queue state, camera feature flags, lighting, update state and recognized module versions. It includes no camera stream or credentials. Changed data is sampled at most once per minute with a 15-minute refresh when reports arrive.
- `bambu:ams` includes the slot material, color, remaining percentage and optional sub-brand, weight, length and drying settings. Fields ending in `_raw` preserve device values without assuming units. Spool metadata and rounded percentages cannot establish gram consumption.
- `explore` writes local HEC envelopes to `events.ndjson`. `fields.json` contains field paths, types and counts. Use `replay` only with MQTT messages or a private capture. Keep any `private.ndjson` file local because it can contain credentials.

- `bambu:filament` records reported source, active nozzle and per-extruder assignment changes immediately, independently of telemetry sampling. Initial values are marked separately. `source_switched` means the reported selected AMS source differs from the previous non-empty source, including across an unload during that observation. Assignment changes retain the raw firmware words and are not counted as confirmed physical filament changes.
- Every observed print has a separate `job_id` on its related events. Legacy data without an ID remains available in the job detail dashboard through a printer/time-window fallback. The Dashboards are included in `splunk/bambulab_app/`.
