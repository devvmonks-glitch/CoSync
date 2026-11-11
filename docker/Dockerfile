# Build context is the repository root (the server compiles the protocol sources from UnityPackage/).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Server/CoSync.Server.csproj Server/
RUN dotnet restore Server/CoSync.Server.csproj
COPY Server/ Server/
COPY UnityPackage/Editor/Protocol/ UnityPackage/Editor/Protocol/
RUN dotnet publish Server/CoSync.Server.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV COSYNC_DATA=/data
# Named volumes copy this directory's ownership, so the non-root app user can write users.json.
RUN mkdir /data && chown $APP_UID /data
VOLUME /data
USER $APP_UID
ENTRYPOINT ["dotnet", "CoSync.Server.dll"]
