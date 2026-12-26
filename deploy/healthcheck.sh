#!/bin/bash
# Container health check: asks Kenny's readiness endpoint. Bash, because the runtime image has neither curl nor wget.
set -eu
exec 3<>"/dev/tcp/127.0.0.1/${ASPNETCORE_HTTP_PORTS:-8080}"
printf 'GET /readyz HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n' >&3
read -r -t 8 status <&3
case $status in
    *" 200 "*) exit 0 ;;
    *) exit 1 ;;
esac
