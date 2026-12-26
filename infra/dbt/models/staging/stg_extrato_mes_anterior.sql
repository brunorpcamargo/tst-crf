{{ config(materialized='table') }}

-- Extrato do mes anterior exportado em lote para Delta no MinIO.
-- O caminho e configuravel por DELTA_EXTRATO_URI / --vars.
select *
from delta_scan('{{ var("delta_extrato_uri", env_var("DELTA_EXTRATO_URI", "s3://ledger-delta/extrato/mes_anterior")) }}')
