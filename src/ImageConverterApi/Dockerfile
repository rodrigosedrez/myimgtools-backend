FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY MyImgTools.slnx ./
COPY src/Domain/Domain.csproj src/Domain/
COPY src/Aplication/Aplication.csproj src/Aplication/
COPY src/ImageConverterApi/ImageConverterApi.csproj src/ImageConverterApi/

RUN dotnet restore src/ImageConverterApi/ImageConverterApi.csproj

COPY src/Domain/ src/Domain/
COPY src/Aplication/ src/Aplication/
COPY src/ImageConverterApi/ src/ImageConverterApi/

RUN dotnet publish src/ImageConverterApi/ImageConverterApi.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8084
EXPOSE 8084

ENTRYPOINT ["dotnet", "ImageConverterApi.dll"]
