# SPO2SQL — one-shot scheduled synchronizer.
# Build:  docker build -t spo2sql:local .
# Run:    docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local --validate-only
#         docker run --rm --env-file spo2sql.env -v /path/to/XmlConfig:/app/XmlConfig:ro spo2sql:local
# See deployment/environment.example for the SPO2SQL_* variables.

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/SPO2SQL.Console/SPO2SQL.Console.csproj \
      -c Release -r linux-x64 --self-contained false \
      -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0@sha256:2aab48e9619381d996363a9cdfc23d7f3b3c33a4d86f79e8c5c5b9be716ed7ab AS runtime
WORKDIR /app
RUN groupadd --system spo2sql && useradd --system --gid spo2sql --home-dir /home/spo2sql --create-home spo2sql
ENV HOME=/home/spo2sql
COPY --from=build /app/publish ./
USER spo2sql
ENTRYPOINT ["./SPO2SQL.Console"]
CMD ["--validate-only"]
