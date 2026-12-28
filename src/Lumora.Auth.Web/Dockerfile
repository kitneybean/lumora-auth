FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Lumora.Auth.slnx ./
COPY src/ src/
RUN dotnet publish src/Lumora.Auth.Web/Lumora.Auth.Web.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
ARG LUMORA_IMAGE_REVISION=unknown
LABEL org.opencontainers.image.source="https://github.com/kitneybean/lumora-auth" \
      org.opencontainers.image.revision=${LUMORA_IMAGE_REVISION}
ENV LUMORA_IMAGE_REVISION=${LUMORA_IMAGE_REVISION}
EXPOSE 8080
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data \
    && chown "$APP_UID" /data
VOLUME /data
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl --fail --silent http://127.0.0.1:8080/healthz || exit 1
ENTRYPOINT ["dotnet", "Lumora.Auth.Web.dll"]
