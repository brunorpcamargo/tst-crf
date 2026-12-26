# syntax=docker/dockerfile:1

# Imagem do runner dbt usado no perfil `analytics` (Delta Lake no MinIO).
# Mesmo projeto de transformacao de infra/dbt e montado em /dbt no runtime.
ARG PYTHON_VERSION=3.12

FROM python:${PYTHON_VERSION}-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    HOME=/home/dbt

RUN groupadd --gid 1654 dbt \
    && useradd --create-home --uid 1654 --gid 1654 --shell /usr/sbin/nologin dbt \
    && mkdir -p /dbt /data \
    && touch /data/.keep \
    && chown -R 1654:1654 /home/dbt /dbt /data

COPY infra/dbt/requirements.txt /tmp/requirements.txt
RUN pip install --no-cache-dir -r /tmp/requirements.txt

WORKDIR /dbt
USER dbt

# Pre-instala as extensoes DuckDB usadas para ler Delta/S3 via httpfs.
# O diretorio fica em /home/dbt/.duckdb (HOME do usuario dbt), fora de /tmp.
RUN python -c "import duckdb; con = duckdb.connect(); [con.execute(f'INSTALL {ext}') for ext in ('httpfs', 'delta')]; con.close()"

ENTRYPOINT ["dbt"]
