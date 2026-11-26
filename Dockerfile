# Build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/StatusRelay.Core/StatusRelay.Core.csproj src/StatusRelay.Core/
COPY src/StatusRelay.Web/StatusRelay.Web.csproj src/StatusRelay.Web/
RUN dotnet restore src/StatusRelay.Web/StatusRelay.Web.csproj
COPY src/ src/
RUN dotnet publish src/StatusRelay.Web/StatusRelay.Web.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
COPY config/statusrelay.example.json ./config/statusrelay.example.json

# The image's non-root "app" user owns the folders that hold state and configuration.
RUN mkdir -p /app/data /app/config && chown -R $APP_UID /app/data /app/config
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080 \
    StatusRelay__DataPath=/app/data \
    StatusRelay__ConfigFile=/app/config/statusrelay.json
EXPOSE 8080
VOLUME ["/app/data"]

ENTRYPOINT ["dotnet", "StatusRelay.Web.dll"]
