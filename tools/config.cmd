@echo off
rem ============================================================
rem  Triada production settings.
rem  Edit this file in Notepad. After moving the folder to
rem  another PC, set the new external host name below.
rem ============================================================

rem Local port. If changed, use the same port in the Tailscale command.
set "TRIADA_PORT=5080"

rem Public host name, for example: p2.tailabcd.ts.net
rem No https:// and no trailing slash. Several names: separate by ;
rem Leave empty until publishing is configured.
set "TRIADA_EXTERNAL_HOST="

rem Owner login. Used only when a new database is created.
set "TRIADA_OWNER_LOGIN=owner"

rem External backup folder and encryption key. Leave empty to disable.
set "TRIADA_BACKUP_EXTERNAL_DIR="
set "TRIADA_BACKUP_KEY="
