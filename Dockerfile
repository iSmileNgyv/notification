FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src ./src
RUN dotnet publish src/Notifications.Host/Notifications.Host.csproj --configuration Release --output /app -m:1

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Notifications__StoragePath=/data/attachments \
    Notifications__KeyPath=/data/keys
RUN mkdir /data && chown "$APP_UID" /data
USER $APP_UID
VOLUME ["/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "Notifications.Host.dll"]
