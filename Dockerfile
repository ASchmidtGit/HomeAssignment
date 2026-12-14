# Build
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Intake.Api/Intake.Api.csproj src/Intake.Api/
RUN dotnet restore src/Intake.Api/Intake.Api.csproj
COPY src/ src/
RUN dotnet publish src/Intake.Api/Intake.Api.csproj -c Release -o /app --no-restore

# Runtime: the API, or the migrator when started with --migrate-and-seed
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Intake.Api.dll"]
