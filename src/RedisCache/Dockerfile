FROM mcr.microsoft.com/dotnet/aspnet:11.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends redis-server \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data

VOLUME ["/data"]
EXPOSE 6379

CMD ["redis-server", "--dir", "/data", "--appendonly", "yes", "--protected-mode", "no", "--bind", "0.0.0.0"]
