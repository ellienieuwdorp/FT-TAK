# FrostTak.Api — multi-stage build. Build context is the repo root.

# ---------- build ----------
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /repo

# Copy solution + project files first so `dotnet restore` is layer-cached across
# source-only changes. Restore the Api project (not the sln) — the sln also lists
# the tests project, which is deliberately excluded from the image build.
COPY FrostTak.sln ./
COPY src/FrostTak.Domain/FrostTak.Domain.csproj src/FrostTak.Domain/
COPY src/FrostTak.Application/FrostTak.Application.csproj src/FrostTak.Application/
COPY src/FrostTak.Infrastructure/FrostTak.Infrastructure.csproj src/FrostTak.Infrastructure/
COPY src/FrostTak.Api/FrostTak.Api.csproj src/FrostTak.Api/
COPY src/FrostTak.Plugins/FrostTak.Plugins.csproj src/FrostTak.Plugins/
RUN dotnet restore src/FrostTak.Api/FrostTak.Api.csproj

COPY src/ src/
RUN dotnet publish src/FrostTak.Api -c Release -o /app --no-restore

# ---------- runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app

# /data holds the SQLite database (zero-dependency runs) and any writable
# settings.json; chown so the non-root `app` user (built into the aspnet image)
# can write to it, including when a named volume is first initialised from here.
RUN mkdir -p /data && chown app:app /data

# gdal-bin provides gdalwarp/gdal_translate for the Elevation feature
# (Copernicus GLO-30 GeoTIFF → DTED data packages).
RUN apt-get update \
    && apt-get install -y --no-install-recommends gdal-bin \
    && rm -rf /var/lib/apt/lists/*

# 8080 = HTTP/SignalR API, 8087 = plaintext CoT, 8089 = mTLS CoT (TAK clients).
ENV ASPNETCORE_URLS=http://+:8080 \
    FtTak__DataDir=/data \
    FtTak__Tcp__Port=8087 \
    FtTak__Tls__Port=8089
EXPOSE 8080 8087 8089 8446 8443

COPY --from=build /app .

# Ship the Markdown documentation so the admin Docs page can serve it at runtime
# (DocsEndpoints reads /app/docs). Root guides are flattened into the same dir.
COPY docs/ ./docs/
COPY README.md DESIGN.md FEATURES.md ./docs/

USER app
ENTRYPOINT ["dotnet", "FrostTak.Api.dll"]
