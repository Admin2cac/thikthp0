FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/Admin.Client/Admin.Client.csproj", "src/Admin.Client/"]
RUN dotnet restore "src/Admin.Client/Admin.Client.csproj"

COPY src/Admin.Client/ src/Admin.Client/
RUN dotnet publish "src/Admin.Client/Admin.Client.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Admin.Client.dll"]
