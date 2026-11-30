#!/usr/bin/env bash
# PostgreSQL 17 descartável para a suíte do DANTE no CI (#337).
#
# O runner self-hosted não tem Docker (o usuário do runner não está no grupo docker, e lhe dar o socket equivaleria a
# root) nem servidor PostgreSQL instalado. Este script obtém os binários fixados do repositório pgdg já configurado no
# host (apt-get download, que confere o hash contra o índice assinado), extrai-os num diretório temporário sem root e
# sobe um cluster próprio do job: só 127.0.0.1, porta livre, autenticação SCRAM com senha aleatória gerada aqui e nunca
# impressa; sem socket Unix (o caminho do diretório temporário pode passar do limite de 107 bytes). Não toca o banco canônico (5432) nem o contêiner de testes local (55433).
#
#   postgres-efemero.sh iniciar <diretório>   sobe o cluster e exporta DANTE_TEST_POSTGRES (GITHUB_ENV) ou imprime em fd 3
#   postgres-efemero.sh parar   <diretório>   para o cluster e apaga o diretório inteiro
set -euo pipefail
umask 077

readonly VERSAO_POSTGRESQL="17.12-1.pgdg26.04+1"
readonly VERSAO_PGVECTOR="0.8.7-2.pgdg26.04+1"
readonly USUARIO="dante_ci"

acao="${1:-}"
raiz="${2:-}"
if [[ -z "$acao" || -z "$raiz" ]]; then
  echo "uso: $0 iniciar|parar <diretório>" >&2
  exit 2
fi

bin="$raiz/root/usr/lib/postgresql/17/bin"

parar() {
  if [[ -x "$bin/pg_ctl" && -f "$raiz/data/postmaster.pid" ]]; then
    "$bin/pg_ctl" -D "$raiz/data" -m fast -w stop >/dev/null || "$bin/pg_ctl" -D "$raiz/data" -m immediate -w stop >/dev/null || true
  fi
  rm -rf -- "$raiz"
}

porta_livre() {
  local p
  for _ in $(seq 1 50); do
    p=$(( 40000 + RANDOM % 20000 ))
    if ! ss -Hltn "sport = :$p" | grep -q .; then echo "$p"; return 0; fi
  done
  echo "nenhuma porta livre encontrada" >&2
  return 1
}

iniciar() {
  if [[ -e "$raiz" ]]; then
    echo "diretório já existe: $raiz" >&2
    exit 1
  fi
  mkdir -p "$raiz"/{pacotes,root}

  (cd "$raiz/pacotes" && apt-get download -q "postgresql-17=$VERSAO_POSTGRESQL" "postgresql-17-pgvector=$VERSAO_PGVECTOR" >/dev/null)
  for deb in "$raiz"/pacotes/*.deb; do dpkg-deb -x "$deb" "$raiz/root"; done

  local faltando
  faltando=$(ldd "$bin/postgres" | grep 'not found' || true)
  if [[ -n "$faltando" ]]; then
    echo "bibliotecas ausentes para o postgres:" >&2
    echo "$faltando" >&2
    exit 1
  fi

  local senha
  senha=$(head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40)
  if [[ -n "${GITHUB_ACTIONS:-}" ]]; then echo "::add-mask::$senha"; fi
  printf '%s\n' "$senha" > "$raiz/senha"

  "$bin/initdb" -D "$raiz/data" -U "$USUARIO" --pwfile="$raiz/senha" --auth-local=scram-sha-256 --auth-host=scram-sha-256 \
    --encoding=UTF8 --locale=C.UTF-8 >/dev/null
  rm -f -- "$raiz/senha"

  local porta
  porta=$(porta_livre)
  "$bin/pg_ctl" -D "$raiz/data" -l "$raiz/postgres.log" -w -t 60 \
    -o "-c listen_addresses=127.0.0.1 -c port=$porta -c unix_socket_directories= -c timezone=Etc/UTC" start >/dev/null

  local conexao="Host=127.0.0.1;Port=$porta;Username=$USUARIO;Password=$senha;Database=postgres"
  local versao vetor
  versao=$(PGPASSWORD="$senha" psql -h 127.0.0.1 -p "$porta" -U "$USUARIO" -d postgres -XAtc 'SHOW server_version')
  vetor=$(PGPASSWORD="$senha" psql -h 127.0.0.1 -p "$porta" -U "$USUARIO" -d postgres -XAtc \
    "SELECT default_version FROM pg_available_extensions WHERE name = 'vector'")
  if [[ "$versao" != 17.* || -z "$vetor" ]]; then
    echo "cluster inesperado: server_version='$versao' pgvector='$vetor'" >&2
    exit 1
  fi
  echo "PostgreSQL $versao (pacote $VERSAO_POSTGRESQL), pgvector $vetor disponível, 127.0.0.1:$porta, usuário $USUARIO"

  if [[ -n "${GITHUB_ENV:-}" ]]; then
    echo "DANTE_TEST_POSTGRES=$conexao" >> "$GITHUB_ENV"
  else
    # Fora do Actions: a string vai para o fd 3, que o chamador redireciona para um arquivo privado.
    echo "$conexao" >&3
  fi
}

case "$acao" in
  iniciar) iniciar ;;
  parar) parar ;;
  *) echo "ação desconhecida: $acao" >&2; exit 2 ;;
esac
