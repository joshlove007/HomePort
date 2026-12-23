# syntax=docker/dockerfile:1

# The SDK stage runs on the build machine's architecture and cross-publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
ARG VCS_REF=unknown
WORKDIR /src

# Project and lock files first, so the restore layer is cached until a dependency changes.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig llms.txt ./
COPY src/HomePort.Data/HomePort.Data.csproj src/HomePort.Data/packages.lock.json src/HomePort.Data/
COPY src/HomePort.Import/HomePort.Import.csproj src/HomePort.Import/packages.lock.json src/HomePort.Import/
COPY src/HomePort.Integrations/HomePort.Integrations.csproj src/HomePort.Integrations/packages.lock.json src/HomePort.Integrations/
COPY src/HomePort.Web/HomePort.Web.csproj src/HomePort.Web/packages.lock.json src/HomePort.Web/
RUN dotnet restore src/HomePort.Web/HomePort.Web.csproj -a "$TARGETARCH"

COPY src/ src/
COPY docs/vectors/pairing-words.txt docs/vectors/
# Licenses of the bundled icon fonts, copied next to HomePort.Web.dll.
COPY THIRD-PARTY-NOTICES.txt ./
RUN dotnet publish src/HomePort.Web/HomePort.Web.csproj -c Release -a "$TARGETARCH" --no-restore \
      -o /app -p:UseAppHost=false -p:SourceRevisionId="$VCS_REF" \
 && mkdir -p /config

# The chiseled image lacks two things HomePort needs, and Canonical's chisel tool cuts just those (and what they depend
# on) out of the Ubuntu packages, so the final image still has no shell or package manager:
# - the native OpenLDAP client library, for AD/LDAP sign-in;
# - time zone data (/usr/share/zoneinfo), without which .NET on Linux knows only UTC: browser zones like Europe/London,
#   calendar feed TZIDs, cron schedules and a TZ setting would all fall back to UTC or a fixed offset. tzdata-legacy adds
#   the older names some browsers and calendar feeds still use (Asia/Calcutta, Europe/Kiev, US/Central).
# InvariantGlobalization stays on: HomePort formats with the invariant culture, so ICU (the "-extra" base image, about
# 16 MB more to download) would only add Windows zone names in calendar feeds, which fall back to the feed's own
# VTIMEZONE anyway.
FROM --platform=$BUILDPLATFORM ubuntu:26.04 AS slices
ARG TARGETARCH
ARG BUILDARCH
ARG CHISEL_VERSION=v1.5.1
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl \
 && base="https://github.com/canonical/chisel/releases/download/${CHISEL_VERSION}/chisel_${CHISEL_VERSION}_linux_${BUILDARCH}.tar.gz" \
 && curl -fsSL -o /tmp/chisel.tgz "$base" && curl -fsSL -o /tmp/chisel.tgz.sha384 "$base.sha384" \
 && cd /tmp && echo "$(cut -d' ' -f1 chisel.tgz.sha384)  chisel.tgz" | sha384sum -c - \
 && tar -xzf /tmp/chisel.tgz -C /usr/local/bin chisel \
 && mkdir /rootfs \
 && chisel cut --arch "$TARGETARCH" --release ubuntu-26.04 --root /rootfs \
      libldap2_libs tzdata_zoneinfo tzdata-legacy_zoneinfo

# Ubuntu chiseled: no shell, no package manager, runs as the non-root "app" user.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled
COPY --from=slices /rootfs/ /
WORKDIR /app
COPY --from=build /app ./
COPY --from=build --chown=$APP_UID:$APP_UID /config /config

# /config holds the database, its backups and the Data Protection keys.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0 \
    HomePort__DataPath=/config
EXPOSE 8080
VOLUME ["/config"]
USER $APP_UID

HEALTHCHECK --interval=30s --timeout=6s --start-period=20s --retries=3 \
  CMD ["dotnet", "HomePort.Web.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "HomePort.Web.dll"]
