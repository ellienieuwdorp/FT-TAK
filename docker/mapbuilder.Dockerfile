# FT-TAK Map Builder sidecar — Planetiler (OSM → vector MBTiles, with building
# heights) driven by a file queue on the shared /mapdata volume. The api drops
# a job JSON into /mapdata/jobs; this watcher runs Planetiler and writes the
# package + a status file. Keeps the heavy JDK/build off the api container; it
# only works while a build is queued, idle otherwise.
FROM eclipse-temurin:21-jre

ARG PLANETILER_VERSION=0.8.3
RUN apt-get update && apt-get install -y --no-install-recommends jq curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && curl -fsSL -o /planetiler.jar \
       "https://github.com/onthegomap/planetiler/releases/download/v${PLANETILER_VERSION}/planetiler.jar"

COPY docker/mapbuilder-watch.sh /mapbuilder-watch.sh
RUN chmod +x /mapbuilder-watch.sh

# Build memory ceiling — overridable per deployment.
ENV MAPBUILDER_XMX=2g
VOLUME /mapdata
ENTRYPOINT ["/mapbuilder-watch.sh"]
