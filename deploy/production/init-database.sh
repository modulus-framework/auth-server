#!/bin/sh
# Runs once, on an empty database volume (docker-entrypoint-initdb.d). Creates the database's owner for the migrator: not a superuser, and unable to pass row level security.
# The password goes through a psql variable read from the environment, so it is in no command line.
set -eu
psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d postgres <<'SQL'
\getenv password MIGRATOR_DB_PASSWORD
CREATE ROLE synvro_migrator LOGIN NOSUPERUSER NOBYPASSRLS CREATEROLE REPLICATION PASSWORD :'password';
CREATE DATABASE synvro OWNER synvro_migrator;
SQL
