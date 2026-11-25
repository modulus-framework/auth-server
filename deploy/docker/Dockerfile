# One Dockerfile for every .NET host. Build: docker build -f deploy/docker/Dockerfile --build-arg PROJECT=Synvro.Host.Web .
# Production images are pinned by digest at release time (docs/operations/deployment.md section 7).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props ./
COPY src ./src
RUN dotnet publish "src/Host/${PROJECT}/${PROJECT}.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG PROJECT
ENV APP_DLL=${PROJECT}.dll \
    ASPNETCORE_URLS="http://+:8080;http://+:9464" \
    DOTNET_EnableDiagnostics=0
WORKDIR /app
COPY --from=build /app/publish .
USER app
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet /app/${APP_DLL}"]
