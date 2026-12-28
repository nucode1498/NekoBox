# The lobby server only. Build from the repository root.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY NekoBox.Common/ NekoBox.Common/
COPY NekoBox.Server/ NekoBox.Server/
RUN dotnet publish NekoBox.Server/NekoBox.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV Hosted=true
USER $APP_UID
ENTRYPOINT ["dotnet", "NekoBox.Server.dll"]
