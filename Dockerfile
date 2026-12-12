FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /build
ARG CACHEBUST=20261213
RUN git clone --depth=1 https://github.com/Ekwav/websocket-sharp \
    && git init dev && cd dev && git remote add origin https://github.com/Coflnet/HypixelSkyblock.git \
    && git fetch --depth=1 origin 2df0f7c7a34c8c04653e4cf7c02ab6805876eb7a \
    && git checkout --detach FETCH_HEAD && cd .. \
    && git clone --depth=1 https://github.com/Coflnet/SkyFilter.git \
    && git clone --depth=1 https://github.com/Coflnet/SkyBackendForFrontend.git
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

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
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

