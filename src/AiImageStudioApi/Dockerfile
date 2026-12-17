# Stage 1: Build (.NET 11 SDK)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY MyImgTools.slnx ./
COPY src/Domain/Domain.csproj src/Domain/
COPY src/Aplication/Aplication.csproj src/Aplication/
COPY src/AiImageStudioApi/AiImageStudioApi.csproj src/AiImageStudioApi/

RUN dotnet restore src/AiImageStudioApi/AiImageStudioApi.csproj

COPY src/Domain/ src/Domain/
COPY src/Aplication/ src/Aplication/
COPY src/AiImageStudioApi/ src/AiImageStudioApi/

RUN dotnet publish src/AiImageStudioApi/AiImageStudioApi.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime (.NET 11 ASP.NET Core + FFmpeg para Thumbnails de Vídeo)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg python3 python3-pip espeak-ng \
    && pip3 install --no-cache-dir --break-system-packages edge-tts \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8083
EXPOSE 8083

COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "AiImageStudioApi.dll"]
