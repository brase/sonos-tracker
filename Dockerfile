FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Use the patched .NET 10 SDK from the builder image.
COPY NuGet.Config ./
COPY src/ src/
RUN dotnet restore src/SonosTrack.Worker/SonosTrack.Worker.fsproj --configfile NuGet.Config
RUN dotnet publish src/SonosTrack.Worker/SonosTrack.Worker.fsproj -c Release --no-restore -p:UseAppHost=false -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

RUN install -d -o app -g app /data
COPY --from=build /publish/ ./

USER app
ENTRYPOINT ["dotnet", "sonos-worker.dll"]
CMD ["run", "--config", "/data/worker.json"]
