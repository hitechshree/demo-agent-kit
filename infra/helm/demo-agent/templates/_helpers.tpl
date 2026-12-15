{{/* Common labels. */}}
{{- define "demo-agent.labels" -}}
app.kubernetes.io/part-of: demo-agent
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/instance: {{ .Release.Name }}
helm.sh/chart: {{ .Chart.Name }}-{{ .Chart.Version | replace "+" "_" }}
{{- end -}}

{{/* Selector labels of one component: (dict "name" <component> "ctx" $). */}}
{{- define "demo-agent.selector" -}}
app.kubernetes.io/name: {{ .name }}
app.kubernetes.io/instance: {{ .ctx.Release.Name }}
{{- end -}}

{{/* Image reference: (dict "image" <name> "ctx" $). */}}
{{- define "demo-agent.image" -}}
{{- $tag := .ctx.Values.global.imageTag | default .ctx.Chart.AppVersion -}}
{{ printf "%s/%s:%s" .ctx.Values.global.imageRegistry .image $tag }}
{{- end -}}

{{/* Pod-level security context for PodSecurity "restricted": (dict "uid" <int> "ctx" $). */}}
{{- define "demo-agent.podSecurityContext" -}}
runAsNonRoot: true
runAsUser: {{ .uid }}
runAsGroup: {{ .uid }}
fsGroup: {{ .uid }}
seccompProfile:
  type: {{ .ctx.Values.podSecurity.seccompProfile }}
{{- end -}}

{{/* Container-level security context: no privilege escalation, read-only root, all capabilities dropped. */}}
{{- define "demo-agent.containerSecurityContext" -}}
allowPrivilegeEscalation: false
readOnlyRootFilesystem: true
runAsNonRoot: true
capabilities:
  drop: ["ALL"]
{{- end -}}

{{- define "demo-agent.imagePullSecrets" -}}
{{- with .Values.global.imagePullSecrets }}
imagePullSecrets:
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/* Fully qualified in-cluster URL of a system-namespace service: (dict "name" <svc> "port" <port> "ctx" $). */}}
{{- define "demo-agent.svcUrl" -}}
{{ printf "http://%s.%s.svc.cluster.local:%v" .name .ctx.Values.namespaces.system .port }}
{{- end -}}

{{/* Proxy env for pods that reach the internet through the egress proxy: (dict "port" <port> "ctx" $). */}}
{{- define "demo-agent.proxyEnv" -}}
- name: HTTP_PROXY
  value: {{ printf "http://egress-proxy.%s.svc.cluster.local:%v" .ctx.Values.namespaces.system .port | quote }}
- name: HTTPS_PROXY
  value: {{ printf "http://egress-proxy.%s.svc.cluster.local:%v" .ctx.Values.namespaces.system .port | quote }}
- name: NO_PROXY
  value: ".svc,.svc.cluster.local,.cluster.local,localhost,127.0.0.1"
{{- end -}}

{{/* Egress rules to the external services named in .names: (dict "names" <list> "ctx" $). */}}
{{- define "demo-agent.externalEgress" -}}
{{- $ext := .ctx.Values.externalServices -}}
{{- range .names }}
{{- $svc := index $ext . | required (printf "externalServices.%s is not defined" .) }}
- to:
  {{- range $svc.cidrs }}
    - ipBlock:
        cidr: {{ . }}
  {{- end }}
  ports:
  {{- range $svc.ports }}
    - port: {{ .port }}
      protocol: {{ .protocol }}
      {{- with .endPort }}
      endPort: {{ . }}
      {{- end }}
  {{- end }}
{{- end }}
{{- end -}}

{{/* NetworkPolicy peer by component name: (dict "name" <name> "ctx" $). */}}
{{- define "demo-agent.peer" -}}
{{- if eq .name "ingress" }}
- namespaceSelector:
    matchLabels:
      kubernetes.io/metadata.name: {{ .ctx.Values.ingress.controllerNamespace }}
{{- else if eq .name "workers" }}
- namespaceSelector:
    matchLabels:
      kubernetes.io/metadata.name: {{ .ctx.Values.namespaces.workers }}
  podSelector:
    matchLabels:
      app.kubernetes.io/name: worker
{{- else }}
- namespaceSelector:
    matchLabels:
      kubernetes.io/metadata.name: {{ .ctx.Values.namespaces.system }}
  podSelector:
    matchLabels:
      app.kubernetes.io/name: {{ .name }}
{{- end }}
{{- end }}
{{- define "demo-agent.portOf" -}}
{{- if hasKey .ctx.Values.static.apps .name }}{{ .ctx.Values.static.port }}{{ else }}{{ .ctx.Values.controlPlane.port }}{{ end -}}
{{- end }}
