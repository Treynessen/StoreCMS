import getpass
import json
import os
from pathlib import Path

settings = Path("/var/www/instrumentshop39/Settings")
password = getpass.getpass("PostgreSQL password for storecms_app: ")
if not password or any(character in password for character in '\r\n\0'):
    raise SystemExit("Empty or invalid password")
data = json.loads((settings / "config.template.json").read_text(encoding="utf-8-sig"))
quoted = '"' + password.replace('"', '""') + '"'
data["DbSettings"]["ConnectionString"] = (
    "Host=127.0.0.1;Port=5432;Database=instrumentshop39;"
    "Username=storecms_app;Password=" + quoted + ";SSL Mode=Disable"
)
os.umask(0o077)
with (settings / "config.json").open("x", encoding="utf-8") as file:
    json.dump(data, file, ensure_ascii=False, indent=2)
    file.write("\n")