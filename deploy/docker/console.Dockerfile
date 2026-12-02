# The web host with the built Identity Console and Account Portal inside it (served at /console/ and /account/ by the host, ADR-007). Build context: the repository root.
FROM docker.io/library/node:22-alpine AS console
WORKDIR /web
COPY web/package.json web/package-lock.json ./
COPY web/shared/package.json shared/
COPY web/console/package.json console/
COPY web/account/package.json account/
# No install script of any package runs (web/README.md).
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY web/shared shared
COPY web/console console
COPY web/account account
# The mock service worker is for development only and must not be shipped.
RUN npm run build -w console && rm -f console/dist/mockServiceWorker.js \
 && npm run build -w account && rm -f account/dist/mockServiceWorker.js

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props ./
COPY src ./src
RUN dotnet publish src/Host/Synvro.Host.Web/Synvro.Host.Web.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ENV APP_DLL=Synvro.Host.Web.dll \
    ASPNETCORE_URLS="http://+:8080;http://+:9464" \
    DOTNET_EnableDiagnostics=0
WORKDIR /app
COPY --from=build /app/publish .
COPY --from=console /web/console/dist ./console
COPY --from=console /web/account/dist ./account
USER app
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet /app/${APP_DLL}"]
