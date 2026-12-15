# Build context is the repository root (see docker-compose.yml).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/FakeWebhookReceiver/FakeWebhookReceiver.csproj src/FakeWebhookReceiver/
RUN dotnet restore src/FakeWebhookReceiver/FakeWebhookReceiver.csproj
COPY src/FakeWebhookReceiver/ src/FakeWebhookReceiver/
RUN dotnet publish src/FakeWebhookReceiver/FakeWebhookReceiver.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "FakeWebhookReceiver.dll"]
