-- Executado automaticamente pelo entrypoint do Postgres apenas na primeira
-- inicializacao do volume (volume vazio). Alteracoes posteriores de schema
-- devem ser feitas por migrations da aplicacao.

-- gen_random_uuid() e nativo no Postgres 13+, mas pgcrypto tambem fornece
-- funcoes uteis (ex.: digest) para o dominio financeiro.
CREATE EXTENSION IF NOT EXISTS pgcrypto;

-- Padroniza o banco em UTC para evitar ambiguidades em timestamps financeiros.
DO $$
BEGIN
    EXECUTE format('ALTER DATABASE %I SET timezone TO ''UTC''', current_database());
END
$$;
