# Kenny for linux/amd64 (docs/deployment.md). Uses no BuildKit-only features, so any Docker since 24 can build it:
#   docker build -t kenny:local .

FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY global.json VERSION Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Kenny.Core/Kenny.Core.csproj src/Kenny.Core/
COPY src/Kenny.Web/Kenny.Web.csproj src/Kenny.Web/
RUN dotnet restore src/Kenny.Web/Kenny.Web.csproj -r linux-x64
COPY src/ src/
# For linux-x64 only: Magick.NET otherwise ships native libraries for every platform.
ARG SOURCE_REVISION
RUN dotnet publish src/Kenny.Web/Kenny.Web.csproj -c Release -r linux-x64 --self-contained false \
    -p:UseAppHost=false -p:SourceRevisionId="$SOURCE_REVISION" -o /app --no-restore

FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
LABEL org.opencontainers.image.source="https://github.com/red-dot-camel/kenny" \
      org.opencontainers.image.title="Kenny" \
      org.opencontainers.image.description="Private scanning and document archive"
RUN apt-get update \
    && apt-get install -y --no-install-recommends ocrmypdf poppler-utils tesseract-ocr-deu tesseract-ocr-eng ghostscript \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# No COPY --chmod: the classic builder does not know it.
COPY deploy/smoke-test.sh deploy/healthcheck.sh /app/
COPY deploy/kenny.sh /app/kenny
RUN chmod 755 /app/smoke-test.sh /app/healthcheck.sh /app/kenny \
    && mkdir -p /data/jobs && chown -R "$APP_UID" /data && chmod 700 /data/jobs
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Kenny__Jobs__Folder=/data/jobs \
    Kenny__Archive__Folder=/data/archive \
    Kenny__Transfer__Folder=/data/transfer \
    Kenny__SignIn__KeyFolder=/data/keys
VOLUME /data
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --retries=3 CMD ["/app/healthcheck.sh"]
ENTRYPOINT ["dotnet", "Kenny.Web.dll"]
