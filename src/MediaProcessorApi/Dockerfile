# Stage 1: Build (.NET 11 SDK)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY MyImgTools.slnx ./
COPY src/Domain/Domain.csproj src/Domain/
COPY src/Aplication/Aplication.csproj src/Aplication/
COPY src/MediaProcessorApi/MediaProcessorApi.csproj src/MediaProcessorApi/

RUN dotnet restore src/MediaProcessorApi/MediaProcessorApi.csproj

COPY src/Domain/ src/Domain/
COPY src/Aplication/ src/Aplication/
COPY src/MediaProcessorApi/ src/MediaProcessorApi/

RUN dotnet publish src/MediaProcessorApi/MediaProcessorApi.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime (.NET 11 ASP.NET Core + FFmpeg para Thumbnails de Vídeo e AVIF)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8082
EXPOSE 8082

COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "MediaProcessorApi.dll"]
