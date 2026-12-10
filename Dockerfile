FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore from the project files alone, so a code-only change reuses the cached package layer.
COPY NextTrain.Core/NextTrain.Core.csproj NextTrain.Core/
COPY NextTrain.Api/NextTrain.Api.csproj NextTrain.Api/
RUN dotnet restore NextTrain.Api/NextTrain.Api.csproj -r linux-x64 -p:PublishReadyToRun=true
COPY . .
# ReadyToRun precompiles the code, so the API starts faster when it wakes from zero replicas.
RUN dotnet publish NextTrain.Api/NextTrain.Api.csproj -c Release -r linux-x64 -p:PublishReadyToRun=true --no-self-contained --no-restore -o /app

# Debian-based runtime, not Alpine/chiseled: DelayNotifier needs tzdata for America/New_York.
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
EXPOSE 8080
ENTRYPOINT ["dotnet", "NextTrain.Api.dll"]
