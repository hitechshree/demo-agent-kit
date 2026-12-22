# One image per control-plane service: docker build --build-arg SERVICE=DemoAgent.Core.Api .
ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG SERVICE
WORKDIR /src
COPY . .
RUN test -n "$SERVICE" && dotnet publish "src/${SERVICE}/${SERVICE}.csproj" -c Release -o /app --locked-mode

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
ARG SERVICE
# Only the Ingestion image sets INSTALL_LIBREOFFICE=1 (PPTX -> PDF for slide decks, ADR 0032).
ARG INSTALL_LIBREOFFICE=0
RUN apt-get update && apt-get install -y --no-install-recommends curl \
    && if [ "$INSTALL_LIBREOFFICE" = "1" ]; then \
         apt-get install -y --no-install-recommends libreoffice-impress-nogui fonts-dejavu-core; \
       fi \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    SERVICE_DLL=${SERVICE}.dll
USER app
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet \"$SERVICE_DLL\""]
