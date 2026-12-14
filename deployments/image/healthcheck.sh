#!/bin/bash
# Docker HEALTHCHECK: asks this container's server for /health/ready without starting another .NET process.
IFS=';,' read -ra ports <<< "${ASPNETCORE_HTTP_PORTS-}"
port=8080
for entry in "${ports[@]}"; do
	entry=${entry//[[:space:]]/}
	if [[ -n $entry ]]; then port=$entry; break; fi
done
exec 2>/dev/null 3<>"/dev/tcp/127.0.0.1/$port" || exit 1
printf 'GET /health/ready HTTP/1.1\r\nHost: 127.0.0.1:%s\r\nConnection: close\r\n\r\n' "$port" >&3
IFS=' ' read -r -t 5 _ status _ <&3 || exit 1
[[ $status == 2?? ]]
