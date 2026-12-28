FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/BulkNotification.Shared/BulkNotification.Shared.csproj", "src/BulkNotification.Shared/"]
COPY ["src/Campaign.Api/Campaign.Api.csproj", "src/Campaign.Api/"]
RUN dotnet restore "src/Campaign.Api/Campaign.Api.csproj"

COPY src/BulkNotification.Shared/ src/BulkNotification.Shared/
COPY src/Campaign.Api/ src/Campaign.Api/
RUN dotnet publish "src/Campaign.Api/Campaign.Api.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Campaign.Api.dll"]
