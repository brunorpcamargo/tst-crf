Desconsiderar recursos de nuvens públicas (blocker,vault,network)
Descondiderar segurança em transito e em repousto (TDE, SSL)
Desconsiderar autorização/autenticação (Cognito, Keycloak,  EntraId)
Desconsiderar alarmistica/observabilidade (Grafana, DataDog, Elasticsearch)
Desconsiderar gateway (ddos, e demais recursos de roteamento, loadbalancer)
Desconsiderar Iac (Terraform)
Desconsiderar pipelines CI/CD (GitHub/DevOps/Bitbucket)
Desconsiderar paralelismo de requisição legado (ex CDC / Streaming / Fanout), que poderiam caputurar e fazer a replicação legado/novo em tempo real, pra validação e migração de dados.
Desconsiderar tipo de publicação Blue/Gren ou Canary

Objetivo que vou focar:
- teste unitario
- teste de carga usando jMeter (10 a 100 req/s, com pico de 200 req/s)
- estrutura contendo código req unico, pra fins de logs (traceId/correlationId)
- indepondencia na requisição, pra fins de evitar duplicação de requisição
- retry, circuit breaker, limites, backoff, timeouts devem ser válidos e ajustaveis
- requisições internas restritas a uso de grpc


O que desejo no final:
- ter 10 contas distintas
- fazer operações de movimentação entre elas
- garantir a saida de um valor da conta A, e entrada na B, sem duplicação
- em caso de erro o saldo das contas não seja afetado, e/ou deve ser extornado
- saldos devem vir de banco relacional - ACID
- extratos devem vir de banco não relacional
- extratos mês anterior, vir de estrutura delta/dbt (não afetando banco relacional, banco não relacional)


A adoção será feita (arquitetura):
- monorepo
- 4 estruturas iniciais
-- 4.1 - pacote nugets, concentrando contratos e estruturas a serem compartilhadas entre api/workers
-- 4.2 - api, em vertical slice
-- 4.3 - worker, responsável por aplicar movimentações
-- 4.4 - worker, responsável por garantir outbox
- pra evitar duplicidade, toda mensagem tem uma assinatura (hash) que sera armazenada por 1 hora, em cache/nosql pra consistencia
- indepondencia é necessária em toda requisição bem como correlationId (que deve ser acionado na partida do recurso, se o processo iniciar na api ela deve navegar pela mensageria, e ser responśavel por vincular logs de momentos distintos do sistema - Rastreabilidade)
- o padrão outbox deve ser iniciado com mongodb (nosql) e depois aplicado a ação no postgresql (acid)
- o saldo será apenas afetado, após a transação entrar no relacional e acionar a transferencia de saldo (portanto, pode haver transações que ocorreram, mas ainda não sensibilizaram o saldo)