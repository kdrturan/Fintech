# syntax=docker/dockerfile:1
# The Notifications service.
# Built from the root of the repository: docker build -f src/Services/Notifications/Banking.Notifications.Service/Dockerfile -t banking-notifications .

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /source

# The project files first, alone: as long as none of them changes, Docker reuses the restored layer and a change of code
# does not download every package again. The packages stay in that layer, not in a cache mount shared by the images: they
# are built at the same time, and several restores filling one empty folder break each other's files.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY --parents src/**/*.csproj ./
RUN dotnet restore src/Services/Notifications/Banking.Notifications.Service/Banking.Notifications.Service.csproj

COPY src/ src/
RUN dotnet publish src/Services/Notifications/Banking.Notifications.Service/Banking.Notifications.Service.csproj --configuration Release --no-restore --output /app /p:UseAppHost=false

# No SDK, no source and no packages from here on: only the runtime and what was published.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
# The time zones, for the nightly reconciliation (Europe/Istanbul), and ICU: Alpine has neither, and .NET would compare text
# by simpler rules than where the tests ran.
RUN apk add --no-cache icu-libs tzdata
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

WORKDIR /app
COPY --from=build /app .

# A user without rights, made by the base image. Port 8080, which needs none, is the base image's default.
USER $APP_UID
ENTRYPOINT ["dotnet", "Banking.Notifications.Service.dll"]
