# Build with the .NET 10 SDK, run on the ASP.NET Core 10 runtime. Both images
# are multi-arch, so this builds natively on the arm64 server.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY devjamin.csproj ./
RUN dotnet restore devjamin.csproj
COPY . .
RUN dotnet publish devjamin.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    DataProtection__KeysPath=/keys
# Login-cookie keys live in the dpkeys volume mounted here (docker-compose.yml).
# The folder is made in the image so a new volume starts owned by the app user.
RUN mkdir /keys && chown app:app /keys
COPY --from=build /out .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "devjamin.dll"]
