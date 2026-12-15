# Stage 1: Build (.NET 11 SDK)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY MyImgTools.slnx ./
COPY src/Domain/Domain.csproj src/Domain/
COPY src/Aplication/Aplication.csproj src/Aplication/
COPY src/PresetsCatalogApi/PresetsCatalogApi.csproj src/PresetsCatalogApi/

RUN dotnet restore src/PresetsCatalogApi/PresetsCatalogApi.csproj

COPY src/Domain/ src/Domain/
COPY src/Aplication/ src/Aplication/
COPY src/PresetsCatalogApi/ src/PresetsCatalogApi/

RUN dotnet publish src/PresetsCatalogApi/PresetsCatalogApi.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime (.NET 11 ASP.NET Core)
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8081
EXPOSE 8081

COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "PresetsCatalogApi.dll"]
