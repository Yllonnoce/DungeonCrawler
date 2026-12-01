#!/usr/bin/env bash
# =============================================================================
# home.sh — the DungeonCrawler cloud server from one menu, started from a
# desktop icon on your own computer. Needs only gcloud, signed in.
#
#   bash deploy/gce/home.sh            the menu
#   bash deploy/gce/home.sh install    put the "DungeonCrawler Server" icon on the desktop
#
# A table of what is running (checked for real, not assumed), then a numbered menu.
# The game-server actions run the server's own control script on the machine
# (DungeonCrawler/deploy/gce/game.sh in the home folder of whoever set it up).
# =============================================================================
set -uo pipefail

# ── Settings ─────────────────────────────────────────────────────────────────
# Which machine this menu controls is read from a small file on this computer,
# so nothing about your own cloud account is written in the script:
#
#   ~/.config/dungeoncrawler-server.conf
#       PROJECT=your-google-cloud-project-id
#       ZONE=us-central1-f
#       INSTANCE=dungeoncrawler
#       PORT=80
CONFIG="${DC_CONFIG:-$HOME/.config/dungeoncrawler-server.conf}"
conf() {  # conf KEY — the value from the settings file, or nothing
  [ -f "$CONFIG" ] || return 0
  sed -n "s/^[[:space:]]*$1[[:space:]]*=[[:space:]]*//p" "$CONFIG" | tail -1 | tr -d '\r"' | sed 's/[[:space:]]*$//'
}
PROJECT="${DC_PROJECT:-$(conf PROJECT)}"
ZONE="${DC_ZONE:-$(conf ZONE)}"
INSTANCE="${DC_INSTANCE:-$(conf INSTANCE)}"
PORT="${DC_PORT:-$(conf PORT)}"
ZONE="${ZONE:-us-central1-f}"
INSTANCE="${INSTANCE:-dungeoncrawler}"
PORT="${PORT:-80}"
# The game's own control script on the machine. It lives in the home folder of
# whoever set the server up, which need not be the user gcloud logs in as, so
# it is looked for under every home folder and run as its owner.
GAME_SH_GLOB='/home/*/DungeonCrawler/deploy/gce/game.sh'

TITLE="DungeonCrawler server"
GCLOUD="${GCLOUD:-gcloud}"
SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"

# Every gcloud call names the project explicitly; the gcloud default is never used.
gc() { "$GCLOUD" "$@" --project "$PROJECT"; }

# --quiet: never stop to ask about SSH keys.
vm_ssh() { gc compute ssh "$INSTANCE" --zone "$ZONE" --quiet --command "$1"; }

# port_open IP — true when the game server's port accepts a connection.
port_open() {
  if [ -n "${DC_PROBE:-}" ]; then "$DC_PROBE" "$1" "$PORT"; return; fi
  timeout 4 bash -c "exec 3<>/dev/tcp/$1/$PORT" 2>/dev/null
}

join_address() {  # join_address IP
  if [ "$PORT" = "80" ]; then echo "ws://$1"; else echo "ws://$1:$PORT"; fi
}

# ── The table ────────────────────────────────────────────────────────────────
# A check is "Name|state|detail"; state is ok, down, off, unknown or info
# (info: not something that runs, so it gets no state word).

state_word() {
  case "$1" in
    ok) echo "running" ;; down) echo "DOWN" ;; off) echo "off" ;;
    unknown) echo "?" ;; *) echo "" ;;
  esac
}

status_table() {
  local c name state detail width=0
  for c in "$@"; do
    name="${c%%|*}"
    [ "${#name}" -gt "$width" ] && width="${#name}"
  done
  for c in "$@"; do
    IFS='|' read -r name state detail <<<"$c"
    printf '  %-*s  %-8s %s\n' "$width" "$name" "$(state_word "$state")" "$detail"
  done
}

# machine_line — "STATUS|IP|STARTED" for this machine, nothing if not found.
# Also fills OTHERS with the state of the project's other machines.
OTHERS=""
machine_line() {
  local list name status ip started mine=""
  OTHERS=""
  list="$(gc compute instances list \
    --format='csv[no-heading,separator="|"](name,status,networkInterfaces[0].accessConfigs[0].natIP,lastStartTimestamp)' \
    2>/dev/null </dev/null)" || list=""
  while IFS='|' read -r name status ip started; do
    [ -n "$name" ] || continue
    if [ "$name" = "$INSTANCE" ]; then
      mine="$status|$ip|$started"
    else
      OTHERS+="${OTHERS:+, }$name is $([ "$status" = "RUNNING" ] && echo running || echo off)"
    fi
  done <<<"$list"
  MACHINE="$mine"
}

gather_checks() {
  local status ip started
  machine_line
  if [ -z "$MACHINE" ]; then
    echo "Machine|unknown|'$INSTANCE' not found in project $PROJECT (or Google could not be reached)"
    echo "Game|unknown|not checked"
  else
    IFS='|' read -r status ip started <<<"$MACHINE"
    if [ "$status" = "RUNNING" ]; then
      local since=""
      since="$(date -d "$started" '+%b %-d %H:%M' 2>/dev/null)" || since=""
      echo "Machine|ok|$INSTANCE · $ip${since:+ · on since $since}"
      if port_open "$ip"; then
        echo "Game|ok|players join with $(join_address "$ip")"
      else
        echo "Game|down|port $PORT on $ip NOT answering (takes a minute after a start)"
      fi
    else
      local word
      case "$status" in
        TERMINATED) word="stopped" ;;
        *)          word="$(echo "$status" | tr '[:upper:]' '[:lower:]')" ;;
      esac
      echo "Machine|off|$INSTANCE · $word"
      echo "Game|off|not checked while the machine is off"
    fi
  fi
  [ -n "$OTHERS" ] && echo "Free tier|info|$OTHERS (free hours are shared between machines)"
  return 0
}

# ── The menu ─────────────────────────────────────────────────────────────────

MENU=(
  "1|start|Start the machine"
  "2|stop|Stop the machine"
  "3|restart|Restart the game (resumes the save)"
  "4|status|Status (refresh)"
  "5|logs|Logs (follow; Ctrl-C comes back here)"
  "6|game|Game status (floor, players)"
  "7|fresh|Fresh game from floor 1"
  "8|update|Update to the latest build"
  "9|address|Show the join address"
  "0|quit|Quit"
)

parse_choice() {
  local key entry
  key="$(echo "$1" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')"
  [ "$key" = "q" ] && { echo quit; return; }
  for entry in "${MENU[@]}"; do
    if [ "${entry%%|*}" = "$key" ]; then
      entry="${entry#*|}"
      echo "${entry%%|*}"
      return
    fi
  done
}

menu_lines() {
  local i half=$(( ${#MENU[@]} / 2 )) l r
  for (( i = 0; i < half; i++ )); do
    l="${MENU[i]}"; r="${MENU[i + half]}"
    printf '  %s  %-40s%s  %s\n' "${l%%|*}" "${l##*|}" "${r%%|*}" "${r##*|}"
  done
}

# ── Actions ──────────────────────────────────────────────────────────────────

current_status() { machine_line; echo "${MACHINE%%|*}"; }
current_ip()     { machine_line; local rest="${MACHINE#*|}"; echo "${rest%%|*}"; }

need_running() {
  [ "$(current_status)" = "RUNNING" ] && return 0
  echo "  The machine is off. Choose 1 to start it first."
  return 1
}

do_start() {
  local status ip i
  status="$(current_status)"
  case "$status" in
    "")      echo "  No machine named '$INSTANCE' in project '$PROJECT'."; return 0 ;;
    RUNNING) echo "  Already running." ;;
    *)       gc compute instances start "$INSTANCE" --zone "$ZONE" || return 0 ;;
  esac
  ip="$(current_ip)"
  echo "  Waiting for the game server on $ip (it starts with the machine)..."
  for i in $(seq 1 36); do
    if port_open "$ip"; then
      echo "  Ready. Players join with: $(join_address "$ip")"
      echo "  The address changes every time the machine is started."
      return 0
    fi
    [ "$i" -lt 36 ] && sleep 5
  done
  echo "  The game server did not answer within 3 minutes. Choose 6 for its status or 5 for the log."
}

do_stop() {
  local status
  status="$(current_status)"
  case "$status" in
    "")         echo "  No machine named '$INSTANCE' in project '$PROJECT'." ;;
    TERMINATED) echo "  Already stopped." ;;
    *)          echo "  Stopping the machine (the game is saved as it goes and resumes next time)..."
                gc compute instances stop "$INSTANCE" --zone "$ZONE" && echo "  Stopped." ;;
  esac
}

# on_server ARG — run the server's own control script with one argument.
on_server() {
  need_running || return 0
  vm_ssh "g=\$(sudo sh -c 'ls $GAME_SH_GLOB 2>/dev/null | head -1'); \
if [ -z \"\$g\" ]; then echo '  game.sh was not found under any home folder on the machine (expected $GAME_SH_GLOB).'; exit 3; fi; \
sudo -u \"\$(sudo stat -c %U \"\$g\")\" -H bash \"\$g\" $1" </dev/null \
    || echo "  That did not finish cleanly; the lines above say why."
}

do_fresh() {
  need_running || return 0
  local answer=""
  read -r -p "  Start a NEW game from floor 1? The current save is kept beside it. [y/N] " answer || answer=""
  case "$answer" in
    y|Y|yes|Yes) on_server fresh ;;
    *)           echo "  The game was left alone." ;;
  esac
}

do_address() {
  need_running || return 0
  echo "  Players join with: $(join_address "$(current_ip)")"
  echo "  (title screen -> Join Server). The address changes every time the machine is started."
}

menu() {
  local line choice checks
  # Ctrl-C ends the running action (logs, a wait), not the menu.
  trap ':' INT
  while true; do
    echo
    echo "$TITLE"
    echo
    mapfile -t checks < <(gather_checks)
    status_table "${checks[@]}"
    echo
    menu_lines
    echo
    if ! read -r -p "> " line; then
      echo
      return 0
    fi
    choice="$(parse_choice "$line")"
    case "$choice" in
      ""|status) continue ;;
      quit)      return 0 ;;
      start)     do_start ;;
      stop)      do_stop ;;
      restart)   on_server restart ;;
      logs)      echo "  Server log. Ctrl-C comes back to the menu."; on_server logs; echo ;;
      game)      on_server status ;;
      fresh)     do_fresh ;;
      update)    on_server update ;;
      address)   do_address ;;
    esac
  done
}

# ── The desktop icon ─────────────────────────────────────────────────────────

desktop_entry() {  # desktop_entry LAUNCHER
  cat <<EOF
[Desktop Entry]
Name=DungeonCrawler Server
Comment=The game server: what is running, start and stop, logs, update, join address
Exec=$1
Terminal=true
Type=Application
Icon=network-server
EOF
}

# The launcher: the menu, and when anything fails the words stay on screen
# until Enter. A desktop session has no shell profile, so gcloud's folder is
# added to PATH here.
launcher_script() {
  cat <<EOF
#!/usr/bin/env bash
# DungeonCrawler server menu (made by \`deploy/gce/home.sh install\`)
export PATH="/snap/bin:\$HOME/google-cloud-sdk/bin:/usr/local/bin:\$PATH"
"$SELF"
status=\$?
if [ \$status -ne 0 ]; then echo; read -r -p "Press Enter to close"; fi
exit \$status
EOF
}

install_icon() {
  local share desktop
  share="${DC_SHARE_DIR:-$HOME/.local/share/dungeoncrawler-server}"
  desktop="${DC_DESKTOP_DIR:-$(xdg-user-dir DESKTOP 2>/dev/null || echo "$HOME/Desktop")}"
  mkdir -p "$share"
  # The icon runs a copy kept on this computer, so it works wherever the
  # repository is (or is not) at the time. Run install again after an update.
  if [ "$SELF" != "$share/dc-home.sh" ]; then
    cp "$SELF" "$share/dc-home.sh"
    chmod 755 "$share/dc-home.sh"
    echo "  wrote $share/dc-home.sh"
  fi
  SELF="$share/dc-home.sh"
  launcher_script > "$share/dc-launch.sh"
  chmod 755 "$share/dc-launch.sh"
  echo "  wrote $share/dc-launch.sh"
  if [ -d "$desktop" ]; then
    desktop_entry "$share/dc-launch.sh" > "$desktop/DungeonCrawler Server.desktop"
    chmod 755 "$desktop/DungeonCrawler Server.desktop"
    gio set "$desktop/DungeonCrawler Server.desktop" metadata::trusted true 2>/dev/null || true
    echo "  icon: $desktop/DungeonCrawler Server.desktop"
  else
    echo "  no Desktop folder; the launcher is $share/dc-launch.sh"
  fi
}

# ── Entry point (skipped when the file is sourced for testing) ───────────────
if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  if [ -z "$PROJECT" ]; then
    echo "The Google Cloud project is not set."
    echo "Create $CONFIG with these lines (see section 2 of docs/server-setup.md):"
    echo "  PROJECT=your-google-cloud-project-id"
    echo "  ZONE=us-central1-f"
    echo "  INSTANCE=dungeoncrawler"
    exit 1
  fi
  case "${1:-}" in
    "")      menu ;;
    install) install_icon ;;
    *)       echo "Usage: $0 [install]" >&2; exit 2 ;;
  esac
fi
