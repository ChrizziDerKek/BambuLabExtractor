# Install BambuLabExtractor with Helm

The collector reads printer status reports from Bambu Cloud and sends selected events to Splunk HEC. The pod needs outbound access to Bambu over HTTPS and MQTT/TLS (TCP ports 443 and 8883) and to the HEC endpoint. It needs no inbound port or direct route to the printer.

Run the Bash examples from the project directory containing the Dockerfile. They use the `data-stack` namespace and the `bambulab-extractor` release. Check your active Kubernetes context first. The Splunk index must already exist, and the HEC token must allow writes to it. The image must trust the certificate used by the HTTPS endpoint.

## 1. Prepare the image

On a single K3s node with Docker, you can import the image locally.

```bash
docker build -t bambulab-extractor:0.1.0 .
docker image save bambulab-extractor:0.1.0 | sudo k3s ctr images import -
```

With the default `image.pullPolicy=Never`, the image must be available on every eligible node. To use a registry, build and push the image to your own repository. Add `--set-string image.repository=registry.example.org/team/bambulab-extractor --set image.pullPolicy=IfNotPresent` to the installation command. If needed, use `--set 'imagePullSecrets[0].name=regcred'` to reference an existing registry Secret. Give each new build a new tag and set `image.tag`. If you leave the tag empty, the chart uses its `appVersion`.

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

If the namespace is missing, create it with `kubectl create namespace data-stack`. The Secret must be in the same namespace as the release. If you already have a suitable Secret, skip this step and set `existingSecret` to its name.

```bash
kubectl -n data-stack create secret generic bambu-tokens \
  --from-file=cloud.token=.bambu/cloud.token \
  --from-file=hec.token=.bambu/hec.token \
  --dry-run=client -o yaml | kubectl apply --server-side -f -
```

Only the collector mounts the two keys. Helm values contain only the Secret name. To renew a session, sign in again and repeat the command that applies the Secret. Then restart the collector with `kubectl -n data-stack rollout restart deployment/bambulab-extractor`.

## 3. Install or upgrade

**Reuse an existing budget** — If the previous manifests are already running, stop the old collector first. Add `--set-string persistence.existingClaim=bambu-budget` to the Helm command below and keep the original time zone so the new pod uses the same counter. First verify that the claim is in the correct namespace and contains the database.

Replace the example URL with your Splunk endpoint and set the time zone to match your Splunk instance before initializing the database. To use the packaged chart, replace `./deploy` with `./bambulab-extractor-0.1.0.tgz`.

```bash
helm upgrade --install bambulab-extractor ./deploy \
  --namespace data-stack \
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
| `splunk.hecUrl` | `https://splunk:8088/services/collector/event` | HTTPS URL with a valid certificate and the HEC event path. |
| `bambu.printer` | empty | All linked printers or a single alias shown at sign-in, such as `bbl-0123456789ab`. |
| `bambu.includeNames` | `false` | Include print job names in status and job events. |
| `bambu.requestSnapshot` | `false` | Request a status report when the collector connects. |
| `existingSecret` | `bambu-tokens` | Name of the Secret containing `cloud.token` and `hec.token`. |
| `persistence.existingClaim` | empty | If set, the chart uses the existing claim and skips claim creation. |
| `persistence.size` | `1Gi` | Size of the new ReadWriteOnce volume for SQLite. |
| `persistence.storageClassName` | empty | Use the cluster default, specify a class such as `local-path` or set `-` for no StorageClass. |
| `persistence.keepOnUninstall` | `true` | Keep the claim created by the chart after uninstalling the release. |

## 4. Check the deployment

```bash
kubectl -n data-stack logs deployment/bambulab-extractor -c init-budget
kubectl -n data-stack logs deployment/bambulab-extractor -c collector --tail=50
kubectl -n data-stack exec deployment/bambulab-extractor -c collector -- dotnet BambuLabExtractor.dll budget
```

The deployment uses one replica and the `Recreate` strategy. An init container creates the database on an empty volume and checks the existing database on subsequent starts. The init container stops if the marker file is present but the database is missing, or if the time zone differs. In that case, check the volume mount and backup. A new volume starts with an empty counter.

After uninstalling the release, you can reuse the claim retained by default in this example with `--set-string persistence.existingClaim=bambulab-extractor-budget`. Run only one collector per daily budget and keep the same claim.
