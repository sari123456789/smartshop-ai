# SmartShop API + Angular frontend (one Cloud Run service, same origin).
# Build context is the repository root:
#   docker build -f backend/Dockerfile -t smartshop-api .

# 1) Angular production assets
FROM node:24-alpine AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY frontend/ ./
RUN npx ng build --configuration production

# 2) ASP.NET Core publish (SDK version pinned by global.json)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src
COPY global.json ./
COPY backend/SmartShop.Api/SmartShop.Api.csproj backend/SmartShop.Api/
RUN dotnet restore backend/SmartShop.Api/SmartShop.Api.csproj
COPY backend/ backend/
RUN dotnet publish backend/SmartShop.Api/SmartShop.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# 3) Runtime: ASP.NET Core runtime only, non-root, Angular served from wwwroot
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    PORT=8080
COPY --from=backend /app ./
COPY --from=frontend /src/frontend/dist/smartshop-frontend/browser ./wwwroot
# Built-in unprivileged "app" user (UID 1654) of the official .NET images.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "SmartShop.Api.dll"]
