# Build context is the REPO ROOT (see docker-compose.yml):
#   docker build -f src/IdemPipeline.Api/Dockerfile .

# ---- Stage 1: build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS builder
WORKDIR /src

# Restore first, from the files that define dependencies only, so this layer is cached until a csproj or a
# package version changes. global.json pins the SDK band; Directory.* carry shared settings and package versions.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/IdemPipeline.Domain/IdemPipeline.Domain.csproj src/IdemPipeline.Domain/
COPY src/IdemPipeline.Infrastructure/IdemPipeline.Infrastructure.csproj src/IdemPipeline.Infrastructure/
COPY src/IdemPipeline.Api/IdemPipeline.Api.csproj src/IdemPipeline.Api/

# Restores the Api project and its two project references. The solution and the test project are deliberately
# NOT used: tests/ is excluded by .dockerignore, and the image doesn't need it.
RUN dotnet restore src/IdemPipeline.Api/IdemPipeline.Api.csproj

COPY src/ src/
RUN dotnet publish src/IdemPipeline.Api/IdemPipeline.Api.csproj -c Release -o /app/publish --no-restore

# ---- Stage 2: runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=builder /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "IdemPipeline.Api.dll"]
