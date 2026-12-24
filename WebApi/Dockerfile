FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS base
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["global.json", "Directory.Build.props", "./"]
COPY ["WebApi/WebApi.csproj", "WebApi/"]
COPY ["Application/Application.csproj", "Application/"]
COPY ["Persistence/Persistence.csproj", "Persistence/"]
COPY ["Domain/Domain.csproj", "Domain/"]
RUN dotnet restore "WebApi/WebApi.csproj"

COPY . .
WORKDIR "/src/WebApi"
RUN dotnet publish "WebApi.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
# Docker copies this private directory into a new named volume on first mount.
RUN mkdir -p /var/identityapi/keys/ring \
    && chown "$APP_UID" /var/identityapi/keys/ring \
    && chmod 700 /var/identityapi/keys/ring
USER $APP_UID
ENTRYPOINT ["dotnet", "WebApi.dll"]
