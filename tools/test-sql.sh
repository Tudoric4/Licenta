#!/usr/bin/env bash
# Throw-away SQL Server Express container for integration tests (cloud / Linux only).
# The real application uses SQL Server Express on Windows; this is only for automated tests.
#
#   tools/test-sql.sh start   start Docker if needed, start the container, wait until ready
#   tools/test-sql.sh env     print an export line for LICENTA_TEST_SQL (use with eval)
#   tools/test-sql.sh stop    remove the container
set -euo pipefail

NAME=licenta-test-sql
IMAGE=mcr.microsoft.com/mssql/server:2022-latest
SQLCMD=/opt/mssql-tools18/bin/sqlcmd
STATE_DIR="${XDG_STATE_HOME:-$HOME/.local/state}/licenta"
PW_FILE="$STATE_DIR/test-sql.pw"

ensure_docker() {
  docker info >/dev/null 2>&1 && return
  mkdir -p "$STATE_DIR"
  # Detached from this shell, so the daemon outlives the command that started it.
  setsid nohup dockerd >"$STATE_DIR/dockerd.log" 2>&1 </dev/null &
  for _ in $(seq 1 30); do
    docker info >/dev/null 2>&1 && return
    sleep 1
  done
  echo "Docker did not start; see $STATE_DIR/dockerd.log" >&2
  exit 1
}

is_ready() {
  docker exec "$NAME" "$SQLCMD" -S localhost -U sa -P "$(cat "$PW_FILE")" -C -b -Q "SELECT 1" >/dev/null 2>&1
}

case "${1:-}" in
  start)
    ensure_docker
    mkdir -p "$STATE_DIR"
    if [ -f "$PW_FILE" ] && is_ready; then
      echo "already running"
      exit 0
    fi
    # A stopped container (for example after Docker restarted) keeps its data and password.
    if [ -f "$PW_FILE" ] && docker start "$NAME" >/dev/null 2>&1; then
      for _ in $(seq 1 60); do
        if is_ready; then
          echo "ready (restarted)"
          exit 0
        fi
        sleep 2
      done
    fi
    docker rm -f "$NAME" >/dev/null 2>&1 || true
    # Random password per container; it never leaves this machine and is not in the repo.
    (umask 077 && printf '%saA1!' "$(openssl rand -hex 16)" >"$PW_FILE")
    docker run -d --name "$NAME" \
      -e ACCEPT_EULA=Y -e MSSQL_PID=Express -e MSSQL_SA_PASSWORD="$(cat "$PW_FILE")" \
      -p 127.0.0.1:1433:1433 "$IMAGE" >/dev/null
    for _ in $(seq 1 60); do
      if is_ready; then
        echo "ready"
        exit 0
      fi
      sleep 2
    done
    echo "SQL Server did not become ready; see: docker logs $NAME" >&2
    exit 1
    ;;
  env)
    [ -f "$PW_FILE" ] || { echo "not started; run: tools/test-sql.sh start" >&2; exit 1; }
    printf "export LICENTA_TEST_SQL='Server=127.0.0.1,1433;User Id=sa;Password=%s;Encrypt=True;TrustServerCertificate=True'\n" "$(cat "$PW_FILE")"
    ;;
  stop)
    docker rm -f "$NAME" >/dev/null 2>&1 || true
    rm -f "$PW_FILE"
    echo "stopped"
    ;;
  *)
    echo "usage: tools/test-sql.sh start|env|stop" >&2
    exit 2
    ;;
esac
