# Образ собирается прямо на сервере (Container Manager / Portainer / docker compose)
# из готового бинарника в папке app/ — компилировать на сервере ничего не нужно.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-alpine

WORKDIR /app
COPY app/ /app/
RUN chmod +x /app/TailSync.Agent

ENV TAILSYNC_CONFIG=/config/config.json
EXPOSE 47800

ENTRYPOINT ["/app/TailSync.Agent"]
