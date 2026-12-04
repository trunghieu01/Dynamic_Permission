FROM mcr.microsoft.com/dotnet/sdk:7.0 AS build
WORKDIR /src

COPY . .

# Restore NuGet packages
RUN dotnet restore "src/DynamicPermission.API/DynamicPermission.API.csproj"

RUN dotnet publish "src/DynamicPermission.API/DynamicPermission.API.csproj" \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:7.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "DynamicPermission.API.dll"]
