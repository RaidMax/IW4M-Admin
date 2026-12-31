#!/bin/sh
# Healthy when the webfront answers on the port it is configured to use.
CONFIG="${1:-/app/Configuration/IW4MAdminSettings.json}"

setting() {
    sed -nE 's/.*"'"$1"'"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' "$CONFIG" 2>/dev/null | head -n 1
}

# WebfrontBindUrl is the name older configurations use, and it wins until it has been migrated.
url=$(setting WebfrontBindUrl)
url=${url:-$(setting BindUrl)}
url=${url:-http://0.0.0.0:1624}

port=$(echo "$url" | sed -nE 's#^[A-Za-z]+://[^/]*:([0-9]+)(/.*)?$#\1#p')
if [ -z "$port" ]; then
    case "$url" in
        https:*) port=443 ;;
        *) port=80 ;;
    esac
fi

# With UseSsl the same port only speaks HTTPS, and its certificate won't be for localhost.
for scheme in http https; do
    status=$(curl -sk -m 4 -o /dev/null -w '%{http_code}' "$scheme://localhost:$port/api/information/stats")
    [ "$status" = "200" ] && exit 0
done

echo "The webfront did not answer on port $port (last status: $status)"
exit 1
