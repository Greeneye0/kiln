# Community HashiCorp Nomad job template for the Kiln Enshrouded dedicated server image
# (registry.frostdev.io/kiln/server:latest).
#
# Contributed by sneh0nja (https://github.com/sneh0nja).
# Intended for advanced hosts already running HashiCorp Nomad with Docker or Podman.
#
# Assumptions in this template (optional blocks are marked below so you can strip them out):
#   - Bridge networking for per-instance network namespace isolation
#   - A pre-registered Nomad host volume named "enshrouded.<id>.data"
#     (see enshrouded.example.volume.hcl)
#   - Traefik reading services from Consul Catalog, with Consul Connect service mesh
#     for the Kilnwarden web panel
#   - HashiCorp Vault KV v2 storing PASSWORD_ADMIN and PASSWORD_PLAYER at
#     kv/data/nomad/<namespace>/enshrouded.<id>
#
# Example run:
#   nomad run \
#     -var='id=example' \
#     -var='name=Example Server' \
#     -var='port=16637' \
#     -var='admin_domain=panel.example.com' \
#     enshrouded.template.hcl
#
# If you use Consul Connect with intentions enabled, allow Traefik to reach Kilnwarden:
#   consul intention create traefik enshrouded-example-admin

## Variables used at job creation

# Internal ID of the server. Used to name the Nomad job, host volume, Consul services, and Traefik router.
variable "id" {
  type = string
}

# Game port (UDP; Enshrouded uses a single UDP port for game traffic and server queries).
variable "port" {
  type = number
}

# Optional separate TCP listen port for the Kiln control port.
# Defaults to var.port (TCP on the same port number as the UDP game port).
variable "admin_port" {
  type    = number
  default = null
}

# Server name displayed to players.
# Defaults to var.id.
variable "name" {
  type    = string
  default = null
}

# Max player count.
variable "player_count" {
  type    = number
  default = 4
}

# Voice chat mode ("Global" or "Proximity").
variable "voice_chat" {
  type    = string
  default = "Global"
}

# Difficulty preset ("Default", "Relaxed", "Hard", "Survival", "Custom", etc.).
variable "difficulty" {
  type    = string
  default = "Default"
}

# Bare DNS hostname for the Kilnwarden admin panel (recommended for TLS/Traefik and KILNWARDEN_ALLOWED_HOSTS).
# Falls back to the node's fingerprinted IP address if unset (untested).
variable "admin_domain" {
  type    = string
  default = null
}

# GID used to run the server inside the container (mapped to a host GID under rootless Podman).
variable "gid" {
  type    = number
  default = 1000
}

# UID used to run the server inside the container (mapped to a host UID under rootless Podman).
variable "uid" {
  type    = number
  default = 1000
}

## Local variables for non-static defaults
locals {
  effective_name         = coalesce(var.name, "${var.id}")
  effective_admin_domain = coalesce(var.admin_domain, "${attr.unique.network.ip-address}")
  effective_admin_port   = coalesce(var.admin_port, "${var.port}")
}

## Main job definition
job "enshrouded.instance" {
  # Parameterized job ID. Note that some Nomad UI views display the static block label
  # "enshrouded.instance" when IDs are set dynamically.
  id = "enshrouded.${var.id}"

  # You could pin the job to a node explicitly, but because the host volume normally exists
  # on a single node, the Nomad scheduler places the allocation on that node automatically.

  group "server" {

    network {
      # Bridge network for network namespace isolation.
      mode = "bridge"

      # Reserve the game port (matching container port and host port).
      port "game" {
        static = var.port
        to     = var.port
      }

      # Reserve a separate Kiln control port if admin_port is set.
      dynamic "port" {
        for_each = compact([var.admin_port])
        labels   = ["admin"]
        content {
          static = port.value
          to     = port.value
        }
      }
    }

    # Mount the per-instance host volume (register it before starting the job).
    # Host volumes are recommended over network volumes due to savegame I/O latency.
    volume "game-data" {
      type   = "host"
      source = "enshrouded.${var.id}.data"
    }

    # Register a service for the game and Kiln control port.
    # Bound directly on the bridge interface: UDP cannot traverse Consul Connect, and the
    # Kiln control port is raw TLS over TCP.
    service {
      name = "enshrouded-${var.id}"
      port = "game"
    }

    # Register a service for the Kilnwarden web panel.
    # Configured for Consul Connect: Kilnwarden binds to 127.0.0.1 inside the container and is
    # only reachable through the service mesh sidecar.
    # Without Consul Connect: remove the connect block and traefik.consulcatalog.connect tag,
    # expose port 8080 in the network block above, set KILNWARDEN_BIND=0.0.0.0 below, and set
    # KILNWARDEN_TRUSTED_PROXIES to your reverse proxy's IP/CIDR.
    service {
      name = "enshrouded-${var.id}-admin"
      port = 8080

      # OPTIONAL - REQUIRES CONSUL CONNECT
      # Sidecar proxy for service mesh traffic.
      connect {
        sidecar_service {}
      }

      # Routing tags so Traefik discovers the Kilnwarden panel from Consul Catalog.
      tags = [
        "traefik.enable=true",
        "traefik.consulcatalog.connect=true", # only needed if connectByDefault is false in Traefik
        "traefik.http.routers.${replace(local.effective_admin_domain, ".", "_")}.rule=Host(`${local.effective_admin_domain}`)",
        "traefik.http.routers.${replace(local.effective_admin_domain, ".", "_")}.entrypoints=websecure",
      ]
    }

    task "server" {
      driver = "docker" # podman works as well

      config {
        # Assign the game port. If admin_port is set, the dynamic port stays accessible as well.
        ports = ["game"]

        # You can pin a specific release tag (e.g. 0.2.0-dev.33.22) instead of :latest.
        image = "registry.frostdev.io/kiln/server:latest"

        # Always pull newer builds when tracking :latest (disable if pinning a specific tag).
        force_pull = true
      }

      # OPTIONAL - REQUIRES HASHICORP VAULT
      # Reads secrets from Vault. Without Vault, remove this block and the `with secret`
      # wrapper in the template below, and supply passwords via another secret mechanism.
      vault {
        env          = false
        disable_file = true
        change_mode  = "noop"
      }

      # Mount the host volume into /data.
      volume_mount {
        volume      = "game-data"
        destination = "/data"
      }

      # Environment variables rendered into secrets/env.
      #
      # Adjust defaults (user groups, update/backup cron schedules, modpack URLs, etc.) for
      # your deployment or promote them to Nomad variables if they vary per instance.
      #
      # With Vault enabled, PASSWORD_ADMIN and PASSWORD_PLAYER are read from
      # kv/data/nomad/<namespace>/enshrouded.<id> (ensure the job's Vault policy grants read
      # access when ACLs are enabled). PASSWORD_ADMIN is reused for the in-game Admin group,
      # the Kiln control port, and the Kilnwarden owner account; split them into separate keys
      # if you want distinct credentials.
      template {
        destination = "secrets/env"
        env         = true
        change_mode = "noop"
        data        = <<EOF
{{ with secret (printf "kv/data/nomad/%s/enshrouded.${var.id}" (env "NOMAD_NAMESPACE")) }}
SERVER_NAME=${local.effective_name}
SERVER_IP=0.0.0.0
QUERY_PORT=${var.port}

DATA_DIR=/data
SAVE_DIRECTORY=./savegame
LOG_DIRECTORY=./logs

PUID=${var.uid}
PGID=${var.gid}

KILN_ENABLE=true
KILN_CHANNEL=dev
KILN_VERSION=latest

KILN_CONTROL=on
KILN_CONTROL_PUBLISH=0.0.0.0
KILN_CONTROL_PORT=${local.effective_admin_port}
KILN_CONTROL_PASSWORD={{ .Data.data.PASSWORD_ADMIN }}

KILNWARDEN_ENABLED=true
KILNWARDEN_VERSION=latest
KILNWARDEN_EDITION=github

KILNWARDEN_PORT=8080
KILNWARDEN_BIND=127.0.0.1
KILNWARDEN_USERNAME=admin
KILNWARDEN_PASSWORD={{ .Data.data.PASSWORD_ADMIN }}
KILNWARDEN_TLS_MODE=off
#KILNWARDEN_TLS_CERT=
#KILNWARDEN_TLS_KEY=
KILNWARDEN_REVERSE_PROXY=true
KILNWARDEN_TRUSTED_PROXIES=127.0.0.1,::1
KILNWARDEN_ALLOWED_HOSTS=${local.effective_admin_domain}

KILN_POLICY=ask
KILN_SAMPLES=false
#KILN_MODPACK_URL=
#KILN_MODPACK_SYNC=on_start
#KILN_MODPACK_OPTIONAL=
#KILN_MODPACK_APPLY_SETTINGS=true
#KILN_MODPACK_ALLOW_HTTP=true

UPDATE_ON_START=true
UPDATE_CRON=*/30 * * * *
KILN_HOLD_UNSUPPORTED_GAME_UPDATE=true

BACKUP_ENABLED=true
BACKUP_COMPRESSION=gzip
BACKUP_KEEP=10
BACKUP_CRON=*/15 * * * *
BACKUP_ON_STOP=true
BACKUP_ON_START=false
BACKUP_BEFORE_UPDATE=true

HEALTHCHECK_QUERY=true
HEALTHCHECK_TIMEOUT=3
#HEALTHCHECK_QUERY_HOST=

PREFLIGHT_ON_START=true
AUTO_RESTART=false
RESTART_ON_EXIT=false
MAX_CRASH_RESTARTS=1

STOP_TIMEOUT=90

SERVER_CONFIG_MODE=merge

SERVER_SLOT_COUNT=${var.player_count}
BANNED_ACCOUNTS=[]

GAME_SETTINGS_PRESET=${var.difficulty}
ENABLE_TEXT_CHAT=true
ENABLE_VOICE_CHAT=true
VOICE_CHAT_MODE=${var.voice_chat}

USER_GROUPS={{ sprig_list
  (sprig_dict
    "name"                 "Admin"
    "password"             .Data.data.PASSWORD_ADMIN
    "canKickBan"           true
    "canAccessInventories" true
    "canEditBase"          true
    "canExtendBase"        true
    "reservedSlots"        1
  )
  (sprig_dict
    "name"                 "Player"
    "password"             .Data.data.PASSWORD_PLAYER
    "canKickBan"           false
    "canAccessInventories" true
    "canEditBase"          true
    "canExtendBase"        true
    "reservedSlots"        0
  )
 | toJSON | toJSON }}
{{ end }}
EOF
      }

      # Leave enough headroom for STOP_TIMEOUT (90s) plus a shutdown backup (BACKUP_ON_STOP=true).
      kill_timeout = "120s"

      # Resource baseline for 4 players; increase CPU/RAM for larger slot counts or heavy modpacks.
      resources {
        cpu    = 2000 # MHz (prevents over-allocation when idle; bursts higher under load)
        memory = 8192 # 8 GiB
      }
    }
  }
}
