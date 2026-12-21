# Example Nomad host volume for one Kiln Enshrouded server instance.
# Contributed by sneh0nja (https://github.com/sneh0nja).
#
# Static path (directory already exists on the node):
#   nomad volume register enshrouded.example.volume.hcl
#
# Dynamic host volume via the Nomad mkdir plugin:
#   nomad volume create enshrouded.example.volume.hcl

name      = "enshrouded.example.data"
type      = "host"
host_path = "/opt/enshrouded-servers/example"
node_id   = "<your node id>"

capabilities {
  access_mode     = "single-node-single-writer"
  attachment_mode = "file-system"
}
