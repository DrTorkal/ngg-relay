FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /build
COPY src/ ./src/
RUN dotnet publish src/relay-web/NggRelayWeb.csproj -c Release -o /out --configfile src/relay/NuGet.Config

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out/ ./
ENV PORT=10000 NGG_WEB_BIND=0.0.0.0 ASPNETCORE_ENVIRONMENT=Production DOTNET_EnableDiagnostics=0
USER $APP_UID
EXPOSE 10000
ENTRYPOINT ["dotnet", "NggRelayWeb.dll"]
