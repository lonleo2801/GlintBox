FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY GlintBox.RelayServer/GlintBox.RelayServer.csproj GlintBox.RelayServer/
RUN dotnet restore GlintBox.RelayServer/GlintBox.RelayServer.csproj
COPY GlintBox.RelayServer/ GlintBox.RelayServer/
RUN dotnet publish GlintBox.RelayServer/GlintBox.RelayServer.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:9.0
WORKDIR /app
RUN useradd --system --no-create-home --shell /usr/sbin/nologin glintrelay || true
COPY --from=build /app/publish .
USER glintrelay
EXPOSE 19790/tcp
EXPOSE 19790/udp
ENTRYPOINT ["dotnet", "GlintBox.RelayServer.dll"]
