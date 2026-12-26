# Notification Service — multi-stage build (.NET 10, port 5006).
# JobPlatform.SharedKernel is restored from GitHub Packages; the nuget_token secret is mounted only for restore.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY nuget.config ./
COPY NotifService.sln ./
COPY src/ ./src/
RUN --mount=type=secret,id=nuget_token,required=true \
    GITHUB_TOKEN="$(cat /run/secrets/nuget_token)" dotnet restore src/Notif.Api/Notif.Api.csproj
RUN dotnet publish src/Notif.Api/Notif.Api.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out ./
# Email attachments (EMAIL_ATTACHMENT_PATH, a named volume on /app/data in compose). Docker seeds an empty
# named volume with this directory's ownership, so it must exist and belong to the non-root app user.
RUN mkdir -p /app/data && chown app:app /app/data
EXPOSE 5006
ENV ASPNETCORE_HTTP_PORTS=5006
USER app
ENTRYPOINT ["dotnet", "Notif.Api.dll"]
