FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore from the project files alone, so a code-only change reuses the cached package layer.
COPY NextTrain.Core/NextTrain.Core.csproj NextTrain.Core/
COPY NextTrain.Api/NextTrain.Api.csproj NextTrain.Api/
RUN dotnet restore NextTrain.Api/NextTrain.Api.csproj -r linux-x64 -p:PublishReadyToRun=true
COPY . .
# ReadyToRun precompiles the code, so the API starts faster when it wakes from zero replicas.
RUN dotnet publish NextTrain.Api/NextTrain.Api.csproj -c Release -r linux-x64 -p:PublishReadyToRun=true --no-self-contained --no-restore -o /app

# Ubuntu "chiseled" runtime: no shell or package manager, so a quarter smaller to pull when the API wakes from zero
# (73 MB compressed vs 98 MB for the Debian image). "-extra" keeps tzdata (DelayNotifier and MbtaClient need
# America/New_York) and ICU.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra
# ponytail: runs as root (0) like the Debian image did. The /data Azure Files share is mounted without uid/gid options, so
# its files belong to root, and the app writes the SQLite file there. To drop root, add uid=1654,gid=1654 to the
# volume's mount options first, then delete this line (the image's default user is "app", 1654).
USER 0
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "NextTrain.Api.dll"]
