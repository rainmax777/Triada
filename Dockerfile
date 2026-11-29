# syntax=docker/dockerfile:1

# ---------- сборка ----------
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY Triada.Server/Triada.Server.csproj Triada.Server/
RUN dotnet restore Triada.Server/Triada.Server.csproj

COPY Triada.Server/ Triada.Server/
RUN dotnet publish Triada.Server/Triada.Server.csproj -c Release -o /app/publish /p:UseAppHost=false

# ---------- запуск ----------
FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app

# порт по умолчанию внутри контейнера; облачные платформы задают PORT — он имеет приоритет
ENV ASPNETCORE_ENVIRONMENT=Production \
    TRIADA_DATA_DIR=/data \
    TRIADA_TRUST_PROXY=1 \
    TRIADA_PORT=8080 \
    TRIADA_SEED=none

# база SQLite должна лежать на постоянном диске (volume), иначе данные пропадут при пересборке
RUN mkdir -p /data
VOLUME ["/data"]

COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "Triada.dll"]
