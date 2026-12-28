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


O que eu faria no futuro:
- antes da definição efetiva da arquitetura, mapearia pontos de conectividade externa (como consultas serasa, receita federal, correios, etc) e colocaria pesos e medidas a fim de definir riscos, alternativas (backup, segundo  recurso a ser consumido), e tempo pra cada "salto".
- após ter o referido panorama, definiria estruturas de segurança e qualidade, como SAST, DAST, OWSAP pra garantir que paths, ou falhas na implementação gerem problemas futuros de cybersegurança/performance.
- estruturaria em nivel de infraestrutura, WAF e Gateway, com regras claras de mapeamento e bloqueio automático pra evitar DDos, possiveis mapeamentos de serviços externos (como crawlers, IA, hackers e etc).
- definiria a conectividade limitada, por firewall, inclusive trafego lateral com mTLS e outras estruturas a fim de garantir que recursos só acessem o que devem e quando
- por fim definiria como o acesso seria feito, forma de autenticação/autorização, se existiria quarentena de funcionalidades, registros de dispositivos e etc.
- acrescentaria também fluxo de "feature flag", para funcionalidades novas pra controle rapido e efetivo.
- dedicaria tempo em testes de estresse, forçando afetar cada ponto de falha mapeado, determinando limites que a ferramenta aguenta e posterior definição se escala vertical/horizontal.
- provavelmente, se usado kubernetes, usaria o KEDA pra conseguir escalar horizontalmente de forma rápida com previsibilidade entre (tempo de crescimento, e start da aplicação), pra que quando uma fila ou um recurso tivesse indicio de exaustão outro entrasse em ação (não apenas cpu-ram).
- e em caso de paralelismo de legado/novo, me atentaria nos fluxos/pipeline de dados necessários para garantir integridade entre ações realizadas no ambiente novo e velho, tenham o mesmo resultado mesmo que tenham origems distintas.
- a segregação pra leitura de extrato entre mongodb, parquet/delta, definir o fluxo adequadamente, e se nesse caso vale essa alternativa