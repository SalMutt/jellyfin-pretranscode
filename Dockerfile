FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish Jellyfin.Plugin.PreTranscode -c Release -o /out

FROM jellyfin/jellyfin:latest
COPY --from=build /out/Jellyfin.Plugin.PreTranscode.dll /config/data/plugins/PreTranscode/
