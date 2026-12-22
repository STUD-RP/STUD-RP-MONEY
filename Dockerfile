FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY src/StudRp.Money.Api/StudRp.Money.Api.csproj src/StudRp.Money.Api/
RUN dotnet restore src/StudRp.Money.Api/StudRp.Money.Api.csproj
COPY src/ src/
RUN dotnet publish src/StudRp.Money.Api -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app
COPY --from=build /app .
# Non-root user shipped with the official image.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "StudRp.Money.Api.dll"]
