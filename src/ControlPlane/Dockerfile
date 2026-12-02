FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY src/ControlPlane/ControlPlane.Api.csproj ./ControlPlane/
COPY src/Hic.JobProviders/Hic.JobProviders.csproj ./Hic.JobProviders/
RUN dotnet restore ControlPlane/ControlPlane.Api.csproj

COPY src/ControlPlane/ ./ControlPlane/
COPY src/Hic.JobProviders/ ./Hic.JobProviders/
RUN dotnet publish ControlPlane/ControlPlane.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

EXPOSE 8080
ENTRYPOINT ["dotnet", "ControlPlane.Api.dll"]
