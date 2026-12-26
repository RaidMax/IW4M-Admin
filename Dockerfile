FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends gosu curl && rm -rf /var/lib/apt/lists/*

COPY Configuration/ /app_defaults/Configuration/
COPY Plugins/ /app_defaults/Plugins/
COPY Localization/ /app_defaults/Localization/

COPY . .

RUN chmod +x entrypoint.sh healthcheck.sh

HEALTHCHECK --interval=30s --timeout=10s --start-period=120s --retries=3 \
  CMD ["./healthcheck.sh"]

ENTRYPOINT ["./entrypoint.sh"]
