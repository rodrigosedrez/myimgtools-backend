# Stage 1: Build (.NET 11 SDK)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Copia apenas os arquivos de solução e projeto primeiro para otimizar cache do Docker
COPY MyImgTools.slnx ./
COPY src/Domain/Domain.csproj src/Domain/
COPY src/Aplication/Aplication.csproj src/Aplication/
COPY src/Infrastructure/Infrastructure.csproj src/Infrastructure/
COPY src/CrossCutting/CrossCutting.csproj src/CrossCutting/
COPY src/MainApi/MainApi.csproj src/MainApi/

RUN dotnet restore src/MainApi/MainApi.csproj

# Copia todo o código-fonte e publica em modo Release
COPY src/ src/
RUN dotnet publish src/MainApi/MainApi.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime (.NET 11 ASP.NET Core + FFmpeg para streaming de baixa qualidade na Biblioteca)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "MainApi.dll"]
