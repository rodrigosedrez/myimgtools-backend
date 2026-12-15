FROM mcr.microsoft.com/dotnet/aspnet:11.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends rabbitmq-server \
    && rm -rf /var/lib/apt/lists/* \
    && rabbitmq-plugins enable --offline rabbitmq_management \
    && mkdir -p /var/lib/rabbitmq /etc/rabbitmq

COPY src/RabbitMqBroker/entrypoint.sh /usr/local/bin/rabbitmq-entrypoint.sh
RUN sed -i 's/\r$//' /usr/local/bin/rabbitmq-entrypoint.sh \
    && chmod +x /usr/local/bin/rabbitmq-entrypoint.sh

VOLUME ["/var/lib/rabbitmq"]
EXPOSE 5672 15672

ENTRYPOINT ["/usr/local/bin/rabbitmq-entrypoint.sh"]
