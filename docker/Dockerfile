# syntax=docker/dockerfile:1

# The SDK stage runs on the build machine's architecture and cross-publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG TARGETARCH
ARG VCS_REF=unknown
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/HomePort.Web/HomePort.Web.csproj src/HomePort.Web/
RUN dotnet restore src/HomePort.Web/HomePort.Web.csproj -a "$TARGETARCH"

COPY src/HomePort.Web/ src/HomePort.Web/
RUN dotnet publish src/HomePort.Web/HomePort.Web.csproj -c Release -a "$TARGETARCH" --no-restore \
      -o /app -p:UseAppHost=false -p:SourceRevisionId="$VCS_REF" \
 && mkdir -p /config

# Ubuntu chiseled: no shell, no package manager, runs as the non-root "app" user.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled
WORKDIR /app
COPY --from=build /app ./
COPY --from=build --chown=$APP_UID:$APP_UID /config /config

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0
EXPOSE 8080
VOLUME ["/config"]
USER $APP_UID

HEALTHCHECK --interval=30s --timeout=6s --start-period=20s --retries=3 \
  CMD ["dotnet", "HomePort.Web.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "HomePort.Web.dll"]
