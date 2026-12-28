# Build context is the REPO ROOT (see docker-compose.yml):
#   docker build -f src/IdemPipeline.Sample/Dockerfile .

# ---- Stage 1: build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder
WORKDIR /src

# Restore first, from the files that define dependencies only, so this layer is cached until a csproj or a
# package version changes. global.json pins the SDK band; Directory.* carry shared settings and package versions.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/IdemPipeline/IdemPipeline.csproj src/IdemPipeline/
COPY src/IdemPipeline.Sample/IdemPipeline.Sample.csproj src/IdemPipeline.Sample/

# Restores the sample and the IdemPipeline library it references. The solution and the test project are
# deliberately NOT used: tests/ is excluded by .dockerignore, and the image doesn't need it.
RUN dotnet restore src/IdemPipeline.Sample/IdemPipeline.Sample.csproj

COPY src/ src/
RUN dotnet publish src/IdemPipeline.Sample/IdemPipeline.Sample.csproj -c Release -o /app/publish --no-restore

# ---- Stage 2: runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=builder /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "IdemPipeline.Sample.dll"]
