# FT-TAK Map Builder sidecar — Planetiler (OSM → vector MBTiles, with building
# heights) driven by a file queue on the shared /mapdata volume. The api drops
# a job JSON into /mapdata/jobs; this watcher runs Planetiler and writes the
# package + a status file. Keeps the heavy JDK/build off the api container; it
# only works while a build is queued, idle otherwise.
FROM eclipse-temurin:21-jre

ARG PLANETILER_VERSION=0.8.3
RUN apt-get update && apt-get install -y --no-install-recommends \
      jq curl ca-certificates python3 python3-venv python3-pip osmium-tool \
    && rm -rf /var/lib/apt/lists/* \
    && curl -fsSL -o /planetiler.jar \
       "https://github.com/onthegomap/planetiler/releases/download/v${PLANETILER_VERSION}/planetiler.jar" \
    && python3 -m venv /opt/b3d \
    && /opt/b3d/bin/pip install --no-cache-dir osmium shapely mapbox_earcut numpy pygltflib

# buildings3d: extrude OSM footprints into a 3D Tiles tileset + a footprint
# overlay, for the Map Studio `format:3dbuildings` job (see mapbuilder-watch.sh).
COPY docker/buildings3d/buildings3d.py /buildings3d.py
ENV PY3D=/opt/b3d/bin/python

COPY docker/mapbuilder-watch.sh /mapbuilder-watch.sh
RUN chmod +x /mapbuilder-watch.sh

# Build memory ceiling — overridable per deployment.
ENV MAPBUILDER_XMX=2g
VOLUME /mapdata
ENTRYPOINT ["/mapbuilder-watch.sh"]
