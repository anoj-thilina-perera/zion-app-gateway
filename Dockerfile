FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Zion.AppGateway/Zion.AppGateway.csproj src/Zion.AppGateway/
RUN dotnet restore src/Zion.AppGateway/Zion.AppGateway.csproj
COPY LICENSE THIRD-PARTY-NOTICES.txt ./
COPY src/ src/
RUN dotnet publish src/Zion.AppGateway -c Release -o /out --no-restore
# The image below has no shell, so its folders are made here.
RUN mkdir -p /data/routes /data/copy

# Holds only what .NET needs: no shell and no package manager, so scanners find far less than in the Ubuntu image.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-azurelinux3.0-distroless-extra
WORKDIR /app
LABEL org.opencontainers.image.source="https://github.com/anoj-thilina-perera/zion-app-gateway" \
      org.opencontainers.image.description="A small .NET reverse proxy, built on YARP, for several web apps and APIs behind one address" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version=""
COPY --from=build /out .
COPY --from=build --chown=1654:1654 /data /data
USER 1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "Zion.AppGateway.dll"]
