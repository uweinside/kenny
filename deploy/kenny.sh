#!/bin/sh
# Kenny's commands in the container, such as: docker exec -it kenny /app/kenny accounts add <username> --admin
# The command runs with the container's settings and database, then exits.
exec dotnet /app/Kenny.Web.dll "$@"
