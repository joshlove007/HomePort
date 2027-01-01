# syntax=docker/dockerfile:1

# The shared OwnWaters library is a git submodule: without it this stops first and says so. The files its restore needs
# are picked out here, so a change to the library's code alone doesn't restore again.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS library
COPY external/ /external/
RUN test -d /external/OwnWaters/src \
      || (echo "The shared OwnWaters library is missing. Run: git submodule update --init" && exit 1)
RUN mkdir /restore && cd /external/OwnWaters \
 && cp --parents Directory.Build.props Directory.Build.targets Directory.Packages.props global.json .editorconfig \
      src/*/*.csproj src/*/packages.lock.json /restore/

# The SDK stage runs on the build machine's architecture and cross-publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
ARG VCS_REF=unknown
WORKDIR /src

# Project and lock files first, so the restore layer is cached until a dependency changes.
COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props .editorconfig llms.txt ./
COPY --from=library /restore/ external/OwnWaters/
COPY src/HomePort.Data/HomePort.Data.csproj src/HomePort.Data/packages.lock.json src/HomePort.Data/
COPY src/HomePort.Import/HomePort.Import.csproj src/HomePort.Import/packages.lock.json src/HomePort.Import/
COPY src/HomePort.Integrations/HomePort.Integrations.csproj src/HomePort.Integrations/packages.lock.json src/HomePort.Integrations/
COPY src/HomePort.Web/HomePort.Web.csproj src/HomePort.Web/packages.lock.json src/HomePort.Web/
# PublishReadyToRun: compiled for the processor here, not each time HomePort starts, since every app behind the gate waits for
# a start. The restore needs to know too, it brings the compiler.
RUN dotnet restore src/HomePort.Web/HomePort.Web.csproj -a "$TARGETARCH" -p:PublishReadyToRun=true

COPY src/ src/
COPY external/OwnWaters/src/ external/OwnWaters/src/
COPY docs/vectors/pairing-words.txt docs/vectors/
# Licenses of the bundled icon fonts, copied next to HomePort.Web.dll.
COPY THIRD-PARTY-NOTICES.txt ./
RUN dotnet publish src/HomePort.Web/HomePort.Web.csproj -c Release -a "$TARGETARCH" --no-restore \
      -o /app -p:UseAppHost=false -p:PublishReadyToRun=true -p:HomePortRevision="$VCS_REF" \
 && mkdir -p /config

# The chiseled image lacks two things HomePort needs, and Canonical's chisel tool cuts just those (and what they depend
# on) out of the Ubuntu packages, so the final image still has no shell or package manager:
# - the native OpenLDAP client library, for AD/LDAP sign-in;
# - tzdata-legacy: the older time zone names some browsers and calendar feeds still use (Asia/Calcutta, Europe/Kiev,
#   US/Central). The base image has the current ones.
# This stage also makes a second copy of the small dotnet starter (not of the runtime, which it finds through the links).
# It may have the right to open ports below 1024 if the container gives it (docs/https.md "Ports 443 and 80 without root").
# "p" and not "ep": with "e", Linux refuses to start it at all in a container that doesn't. The usual starter stays as it is.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra AS runtime

FROM --platform=$BUILDPLATFORM ubuntu:26.04 AS slices
ARG TARGETARCH
ARG BUILDARCH
ARG CHISEL_VERSION=v1.5.1
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl libcap2-bin \
 && base="https://github.com/canonical/chisel/releases/download/${CHISEL_VERSION}/chisel_${CHISEL_VERSION}_linux_${BUILDARCH}.tar.gz" \
 && curl -fsSL -o /tmp/chisel.tgz "$base" && curl -fsSL -o /tmp/chisel.tgz.sha384 "$base.sha384" \
 && cd /tmp && echo "$(cut -d' ' -f1 chisel.tgz.sha384)  chisel.tgz" | sha384sum -c - \
 && tar -xzf /tmp/chisel.tgz -C /usr/local/bin chisel \
 && mkdir /rootfs \
 && chisel cut --arch "$TARGETARCH" --release ubuntu-26.04 --root /rootfs \
      libldap2_libs tzdata-legacy_zoneinfo
COPY --from=runtime /usr/share/dotnet/dotnet /rootfs/usr/share/dotnet-ports/dotnet
RUN cd /rootfs/usr/share/dotnet-ports && ln -s ../dotnet/host host && ln -s ../dotnet/shared shared \
 && setcap cap_net_bind_service=p dotnet

# Ubuntu chiseled: no shell, no package manager, runs as the non-root "app" user. "-extra" adds ICU and time zone data.
# HomePort needs ICU so names with accents are the same however a device writes them (é as one character, or e and an
# accent): without it .NET leaves them as they are and says nothing. Numbers and dates still use the invariant culture.
# CI checks both in the built image (--check-text).
FROM runtime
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

# The shared library's commit; HomePort's own is in its version.
ARG OWNWATERS_REF=unknown
LABEL io.github.joshlove007.ownwaters.revision=$OWNWATERS_REF

HEALTHCHECK --interval=30s --timeout=6s --start-period=20s --retries=3 \
  CMD ["dotnet", "HomePort.Web.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "HomePort.Web.dll"]
