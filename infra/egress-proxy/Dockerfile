# Egress proxy (ADR 0028): Squid plus the per-session allowlist helper. squid.conf comes from the Helm ConfigMap.
# Runs as the image's `proxy` user (uid 13) with a read-only root filesystem; /tmp and /var/spool/squid are emptyDirs.
FROM ubuntu/squid:7.2-26.04_stable
RUN apt-get update && apt-get install -y --no-install-recommends python3-minimal && rm -rf /var/lib/apt/lists/*
COPY egress_allowlist.py /usr/local/bin/egress_allowlist.py
USER 13
EXPOSE 3128 3129
ENTRYPOINT ["squid", "-N", "-f", "/etc/squid/conf.d/squid.conf"]
