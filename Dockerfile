ARG DOTNET_VERSION=7.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY ["DynamicPermission.sln", "./"]
COPY ["src/DynamicPermission.API/DynamicPermission.API.csproj", "src/DynamicPermission.API/"]
COPY ["src/DynamicPermission.Application/DynamicPermission.Application.csproj", "src/DynamicPermission.Application/"]
COPY ["src/DynamicPermission.Domain/DynamicPermission.Domain.csproj", "src/DynamicPermission.Domain/"]
COPY ["src/DynamicPermission.Infrastructure/DynamicPermission.Infrastructure.csproj", "src/DynamicPermission.Infrastructure/"]
COPY ["tests/DynamicPermission.IntegrationTests/DynamicPermission.IntegrationTests.csproj", "tests/DynamicPermission.IntegrationTests/"]
COPY ["tests/DynamicPermission.UnitTests/DynamicPermission.UnitTests.csproj", "tests/DynamicPermission.UnitTests/"]

RUN dotnet restore "DynamicPermission.sln"

COPY . .
RUN dotnet test "DynamicPermission.sln" --configuration "${BUILD_CONFIGURATION}" --no-restore --verbosity minimal
RUN dotnet publish "src/DynamicPermission.API/DynamicPermission.API.csproj" \
    --configuration "${BUILD_CONFIGURATION}" \
    --no-restore \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "DynamicPermission.API.dll"]
