{{- define "bambulab-extractor.fullname" -}}
{{- if hasSuffix .Chart.Name .Release.Name -}}
{{- .Release.Name -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name .Chart.Name | trunc 56 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "bambulab-extractor.selectorLabels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
app.kubernetes.io/instance: {{ .Release.Name | quote }}
{{- end -}}

{{- define "bambulab-extractor.labels" -}}
{{ include "bambulab-extractor.selectorLabels" . }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | quote }}
{{- end -}}

{{- define "bambulab-extractor.claim" -}}
{{- default (printf "%s-budget" (include "bambulab-extractor.fullname" .)) .Values.persistence.existingClaim -}}
{{- end -}}

{{- define "bambulab-extractor.container" -}}
image: {{ printf "%s:%s" .Values.image.repository (default .Chart.AppVersion .Values.image.tag) | quote }}
imagePullPolicy: {{ .Values.image.pullPolicy }}
securityContext:
  allowPrivilegeEscalation: false
  readOnlyRootFilesystem: true
  capabilities:
    drop: ["ALL"]
resources:
  {{- toYaml .Values.resources | nindent 2 }}
{{- end -}}

{{- define "bambulab-extractor.env" -}}
- name: BAMBU_DATA_DIR
  value: /state
- name: BAMBU_DAY_ZONE
  value: {{ .Values.budget.dayZone | quote }}
- name: BAMBU_DAILY_MB
  value: {{ .Values.budget.dailyMB | quote }}
- name: DOTNET_EnableDiagnostics
  value: "0"
{{- end -}}

{{- define "bambulab-extractor.mounts" -}}
- name: budget
  mountPath: /state
- name: tmp
  mountPath: /tmp
{{- end -}}
