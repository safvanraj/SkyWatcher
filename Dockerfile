# ============================================================
#  Docker image for SkyWatcher (used by Render, or any Docker host)
#  Step 1 builds the app with the .NET SDK, step 2 runs it
#  on the much smaller ASP.NET runtime image.
# ============================================================

# ---------- 1. Build ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore packages first (this layer is cached until the .csproj changes)
COPY SkyWatcher.csproj ./
RUN dotnet restore

# Copy the rest of the code and publish a release build
COPY . ./
RUN dotnet publish -c Release -o /app --no-restore

# ---------- 2. Run ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./

# Run as the image's built-in non-root user (safer)
USER $APP_UID

# Render tells the app which port to use in the PORT variable.
# Elsewhere we fall back to 8080 (the .NET container default).
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "ASPNETCORE_HTTP_PORTS=${PORT:-8080} exec dotnet SkyWatcher.dll"]
