# Multi-stage Dockerfile — works on BOTH linux/amd64 and linux/arm64 (Oracle Always Free Ampere)
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY ShareMarketApp.csproj ./
RUN dotnet restore ShareMarketApp.csproj
COPY . ./
RUN dotnet publish ShareMarketApp.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app

# Install tzdata so Asia/Kolkata (IST) works accurately on Linux
RUN apt-get update && apt-get install -y --no-install-recommends tzdata curl && rm -rf /var/lib/apt/lists/*
ENV TZ=Asia/Kolkata
ENV ASPNETCORE_URLS=http://0.0.0.0:5055
ENV DOTNET_RUNNING_IN_CONTAINER=true

COPY --from=build /app/publish ./
RUN mkdir -p /app/data

EXPOSE 5055
VOLUME ["/app/data"]

HEALTHCHECK --interval=60s --timeout=5s --retries=3 \
  CMD curl -fsS http://localhost:5055/api/status || exit 1

ENTRYPOINT ["dotnet", "ShareMarketApp.dll"]
