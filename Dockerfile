# SPO2SQL — one-shot scheduled synchronizer.
# Build:  docker build -t spo2sql:local .
# Run:    docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local --validate-only
#         docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local --Application:ValidateOnly=false
# See deployment/environment.example for the SPO2SQL_* variables.

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY . .
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      arm64) RID=linux-arm64 ;; \
      *) RID=linux-x64 ;; \
    esac && \
    dotnet publish src/SPO2SQL.Console/SPO2SQL.Console.csproj \
      -c Release -r "$RID" --self-contained false \
      -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:521b9fe16b7ddb58d74c6b8c2a9a5cce1c1b75cfa9a76a51086a88362a10f4d8 AS runtime
WORKDIR /app
RUN groupadd --system spo2sql && useradd --system --gid spo2sql --home-dir /home/spo2sql --create-home spo2sql
ENV HOME=/home/spo2sql
COPY --from=build /app/publish ./
USER spo2sql
ENTRYPOINT ["./SPO2SQL.Console"]
CMD ["--validate-only"]
