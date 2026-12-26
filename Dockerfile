FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /build
ARG CACHEBUST=20261213
RUN git clone --depth=1 https://github.com/Ekwav/websocket-sharp \
    && git init dev && cd dev && git remote add origin https://github.com/Coflnet/HypixelSkyblock.git \
    && git fetch --depth=1 origin 18814e76d03b1848ac99b618e5860e4eae2e64df \
    && git checkout --detach FETCH_HEAD && cd .. \
    && git clone --depth=1 https://github.com/Coflnet/SkyFilter.git \
    && git clone --depth=1 https://github.com/Coflnet/SkyBackendForFrontend.git
ARG SHARED_GOALS_REVISION=7bd456f1a4631a83c405441bf80f4f29452aefb0
RUN git -C /build/SkyBackendForFrontend fetch --depth=1 origin "$SHARED_GOALS_REVISION" \
    && git -C /build/SkyBackendForFrontend checkout --detach FETCH_HEAD
RUN mkdir -p /build/skyblock/External/api
# Update the published core manifest without changing the pinned source revision.
RUN dotnet add dev/hypixel.csproj package Microsoft.AspNetCore.Mvc.NewtonsoftJson --version 10.0.16 --no-restore \
    && dotnet add dev/hypixel.csproj package Microsoft.Bcl.Cryptography --version 10.0.16 --no-restore
WORKDIR /build/SkyCommand
COPY SkyCommands.csproj SkyCommands.csproj
RUN dotnet restore
COPY . .
RUN dotnet test
RUN dotnet publish -c release -o /app /p:UseAppHost=false /p:PublishReadyToRun=true

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
# apt in the base image has CVE-2026-109518 (HIGH); upgrade it until the base image ships the fix.
RUN apt-get update && apt-get install -y --only-upgrade libssl3t64 openssl apt libapt-pkg6.0t64 libc6 libc-bin && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build --chown=$APP_UID:$APP_UID /app .

ENV ASPNETCORE_URLS=http://+:8000 \
    DOTNET_EnableDiagnostics=0 \
    COMPlus_EnableDiagnostics=0 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    HOME=/tmp \
    TMPDIR=/tmp

USER $APP_UID

ENTRYPOINT ["dotnet", "SkyCommands.dll", "--hostBuilder:reloadConfigOnChange=false"]

