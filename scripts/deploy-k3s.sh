#!/usr/bin/env bash
# Build and deploy a local image on the K3s node that runs this script.
set -euo pipefail

if [[ ${1:-} == "-h" || ${1:-} == "--help" ]]; then
    cat <<'HELP'
Usage: deploy-k3s.sh [values-file] [namespace]

Run on the target K3s node from your deployment directory.
Defaults: ./values.local.yaml, namespace default.
Reuses the existing Kubernetes Secret; creates it from ./secrets/*.token if absent.
Overrides image repository, tag, pull policy and the hostname selector for a local build.

Optional environment variables:
  BAMBU_K3S_NODE        Kubernetes name of this node (default: hostname)
  BAMBU_RELEASE         Helm release name (default: bambulab-extractor)
  BAMBU_SECRET         Kubernetes Secret name (default: bambu-tokens)
  BAMBU_SECRET_DIR     Token directory (default: ./secrets)
HELP
    exit 0
fi
if (( $# > 2 )); then
    echo "Usage: deploy-k3s.sh [values-file] [namespace]" >&2
    exit 2
fi

project_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
chart="$project_dir/helm/BambuLabExtractor"
values_file="${1:-$PWD/values.local.yaml}"
namespace="${2:-default}"
release="${BAMBU_RELEASE:-bambulab-extractor}"
secret="${BAMBU_SECRET:-bambu-tokens}"
secret_dir="${BAMBU_SECRET_DIR:-$PWD/secrets}"
node="${BAMBU_K3S_NODE:-$(hostname)}"
repository="bambulab-extractor"

for executable in docker k3s kubectl helm; do
    command -v "$executable" >/dev/null || { echo "Missing command: $executable" >&2; exit 1; }
done
[[ -f "$values_file" ]] || { echo "Values file missing: $values_file" >&2; exit 1; }

version="$(sed -n 's/^appVersion: *"\{0,1\}\([^" ]*\)"\{0,1\} *$/\1/p' "$chart/Chart.yaml")"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Invalid chart appVersion." >&2; exit 1; }

# Each build gets a distinct tag so Helm always rolls out the intended image.
tag="$version-$(date -u +%Y%m%d%H%M%S)-$$"
node_label="$(kubectl get node "$node" -o 'jsonpath={.metadata.labels.kubernetes\.io/hostname}')"
[[ -n "$node_label" ]] || { echo "No hostname label on node $node." >&2; exit 1; }

args=(
    --namespace "$namespace"
    -f "$values_file"
    --set-string "image.repository=$repository"
    --set-string "image.tag=$tag"
    --set-string "image.pullPolicy=Never"
    --set-string "nodeSelector.kubernetes\.io/hostname=$node_label"
    --set-string "existingSecret=$secret"
)
printf 'Context: %s\nNamespace: %s\nNode: %s\nImage: %s:%s\n' \
    "$(kubectl config current-context)" "$namespace" "$node" "$repository" "$tag"
helm template "$release" "$chart" "${args[@]}" >/dev/null
docker info >/dev/null
k3s ctr images list >/dev/null

# Fail before building if a new Secret cannot be created. Never print its contents.
existing="$(kubectl -n "$namespace" get secret "$secret" --ignore-not-found -o name 2>/dev/null)" || {
    # A missing namespace is expected for a first deployment; other failures must remain visible.
    ns="$(kubectl get namespace "$namespace" --ignore-not-found -o name)"
    [[ -z "$ns" ]] || { echo "Could not read Secret $secret in $namespace." >&2; exit 1; }
    existing=""
}
if [[ -z "$existing" && ( ! -s "$secret_dir/cloud.token" || ! -s "$secret_dir/hec.token" ) ]]; then
    echo "Create the Secret or provide cloud.token and hec.token in $secret_dir." >&2
    exit 1
fi

docker build -t "$repository:$tag" "$project_dir"
docker image save "$repository:$tag" | k3s ctr images import -
if [[ -z "$(kubectl get namespace "$namespace" --ignore-not-found -o name)" ]]; then
    kubectl create namespace "$namespace"
fi
if [[ -z "$existing" ]]; then
    kubectl -n "$namespace" create secret generic "$secret" \
        --from-file=cloud.token="$secret_dir/cloud.token" \
        --from-file=hec.token="$secret_dir/hec.token"
fi

helm upgrade --install "$release" "$chart" "${args[@]}" --wait --timeout 5m
kubectl -n "$namespace" get pods -l "app.kubernetes.io/instance=$release" -o wide
