#!/usr/bin/env bash
# Sanjeevani HMIS: ABDM relay for a server outside India (the MonsterASP demo).
# Run on a small Ubuntu server in India (e.g. Oracle Cloud Always Free, Mumbai or Hyderabad):
#   sudo bash abdm-relay-setup.sh
# It installs tinyproxy on port 8888 that
#   - asks for a user name and password (you choose them now; they are not stored anywhere else),
#   - lets calls through only to *.abdm.gov.in over HTTPS, nothing else.
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run with sudo"; exit 1; }
PORT=8888
read -rp "Relay user name: " RUSER
read -rsp "Relay password (letters and digits, 16 or more): " RPASS; echo
[ ${#RPASS} -ge 16 ] || { echo "Use at least 16 characters"; exit 1; }
[[ "$RPASS" =~ ^[A-Za-z0-9]+$ && "$RUSER" =~ ^[A-Za-z0-9._-]+$ ]] || { echo "Letters and digits only"; exit 1; }

apt-get update -qq && apt-get install -y -qq tinyproxy iptables-persistent >/dev/null
cat > /etc/tinyproxy/abdm-filter <<'F'
^([a-z0-9-]+\.)*abdm\.gov\.in$
F
cat > /etc/tinyproxy/tinyproxy.conf <<C
User tinyproxy
Group tinyproxy
Port $PORT
Timeout 120
LogFile "/var/log/tinyproxy/tinyproxy.log"
LogLevel Connect
MaxClients 50
ConnectPort 443
BasicAuth $RUSER $RPASS
Filter "/etc/tinyproxy/abdm-filter"
FilterType ere
FilterURLs Off
FilterDefaultDeny Yes
DisableViaHeader Yes
C
chmod 640 /etc/tinyproxy/tinyproxy.conf; chgrp tinyproxy /etc/tinyproxy/tinyproxy.conf
systemctl enable --now tinyproxy && systemctl restart tinyproxy
# Oracle's Ubuntu images block new ports in iptables: open the relay port
iptables -C INPUT -p tcp --dport $PORT -j ACCEPT 2>/dev/null || iptables -I INPUT 5 -p tcp -m state --state NEW --dport $PORT -j ACCEPT
netfilter-persistent save >/dev/null
IP=$(curl -s https://ifconfig.me || echo "<this server's public IP>")
echo
echo "Relay is running."
echo "Check from here: curl -s -o /dev/null -w '%{http_code}\n' -x http://$RUSER:<password>@127.0.0.1:$PORT https://dev.abdm.gov.in/gateway/v0.5/sessions -X POST -H 'Content-Type: application/json' -d '{}'"
echo "  (any 4xx answer from ABDM means the relay works; 403 'Filtered' would mean the filter blocked it)"
echo
echo "In the demo's appsettings.Production.json, inside \"Abdm\":"
echo "  \"Proxy\": \"http://$IP:$PORT\", \"ProxyUser\": \"$RUSER\", \"ProxyPassword\": \"<the password you chose>\""
echo "Also open TCP port $PORT in the Oracle console: Networking > Virtual cloud network > Security list > Add ingress rule (source 0.0.0.0/0, TCP $PORT)."
