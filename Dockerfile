FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Zion.AppGateway/Zion.AppGateway.csproj src/Zion.AppGateway/
RUN dotnet restore src/Zion.AppGateway/Zion.AppGateway.csproj
COPY LICENSE THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
RUN dotnet publish src/Zion.AppGateway -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
LABEL org.opencontainers.image.source="https://github.com/anoj-thilina-perera/zion-app-gateway" \
      org.opencontainers.image.description="A small .NET reverse proxy, built on YARP, for several web apps and APIs behind one address" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version=""
COPY --from=build /out .
RUN mkdir -p /data/routes /data/copy && chown $APP_UID:$APP_UID /data /data/routes /data/copy
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Zion.AppGateway.dll"]
