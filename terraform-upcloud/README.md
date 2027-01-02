# UpCloud: moving Foundry VTT here

Handoff notes for whoever (person or agent) sets up Foundry on this server. The
Azure VM that ran it, `rpg-vm`, has been removed from `terraform/`; how it worked is recorded
below, so it can be recreated without digging through git history.

## Where things stand

Done, in this folder:

- `server.tf`: a Debian 13 server in `no-svg1`, `CLOUDNATIVE-1xCPU-4GB`, with a 10 GB
  standard disk, the utility network and a public IPv6 address. No public IPv4.
- `firewall.tf`: SSH from the home /64 only, plus ICMPv6 and DNS and NTP replies.
- State is in Azure (`nygdevtfstate`), applied by `terraform-upcloud-apply.yml`.

Not done: the data disk, cloud-init, Caddy, Foundry, ports 80/443 and DNS.

## How it worked on Azure

- Ubuntu 26.04 minimal on a `Standard_B2s` (2 vCPU, 4 GB), 30 GB OS disk, no VM agent.
- **The server was disposable, the data was not.** Everything worth keeping sat on a
  separate disk, `foundrydata`, that Terraform only read and attached. cloud-init rebuilt
  the rest on first boot.
- Caddy terminated TLS on 80/443 for `rpg.nygard.dev` and proxied to Foundry on `:30000`.
- The NSG let 80/443 in from anywhere, and 22, 30000 and 30001 from the home IP only.
- Azure shut the VM down at 23:00 Oslo time. Starting it was manual.
- Foundry media is served from the `foundry` container on `nygdevcdn`, not by the server.
  That stays in Azure, and the asset URLs do not change.
- The nygard.dev page used to poll `https://rpg.nygard.dev/api/status` cross-origin, so
  Caddy had to answer with a CORS header. The page shows a placeholder for now.

What was on the data disk, mounted at `/foundry`:

| Path | Content | Owner |
|---|---|---|
| `/foundry/foundrydata` | Worlds, modules, config, licence (`--dataPath`) | `srv_foundry` |
| `/foundry/foundryvtt` | The Foundry app; entry point `main.js` | `srv_foundry` |
| `/foundry/home` | Home folder of `srv_foundry` | `srv_foundry` |
| `/foundry/caddy/Caddyfile` | Linked from `/etc/caddy/Caddyfile` | `caddy` |
| `/foundry/caddy/config`, `data` | Caddy's state, certificates included | `caddy` |

The Caddyfile was never in git. It exists only on the old disk.

### The old cloud-init

```yaml
#cloud-config
package_update: true
package_upgrade: true
ssh_deletekeys: false

disk_setup:
  /dev/disk/azure/scsi1/lun0:
    table_type: gpt
    layout: true
    overwrite: false

fs_setup:
  - device: /dev/disk/azure/scsi1/lun0-part1
    filesystem: ext4
    overwrite: false

mounts:
  - ["/dev/disk/azure/scsi1/lun0-part1", "/foundry", "ext4", "defaults,noatime,nofail", "0", "0"]

users:
  - default
  - name: srv_foundry
    system: true
    shell: /bin/bash
    home: /foundry/home

runcmd:
  - apt-get install -y -q debian-keyring debian-archive-keyring apt-transport-https curl
  - curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/gpg.key' | gpg --dearmor -o /usr/share/keyrings/caddy-stable-archive-keyring.gpg
  - curl -1sLf 'https://dl.cloudsmith.io/public/caddy/stable/debian.deb.txt' | tee /etc/apt/sources.list.d/caddy-stable.list
  - curl -fsSL 'https://deb.nodesource.com/setup_current.x' | bash -
  - apt-get install -y -q caddy nodejs
  - mountpoint -q /foundry || mount /foundry
  - chown -R srv_foundry:srv_foundry /foundry/foundrydata /foundry/foundryvtt /foundry/home
  - chown -R caddy:caddy /foundry/caddy
  - systemctl stop caddy
  - ln -sf /foundry/caddy/Caddyfile /etc/caddy/Caddyfile
  - |
    mkdir -p /etc/systemd/system/caddy.service.d
    cat > /etc/systemd/system/caddy.service.d/override.conf << 'EOF'
    [Service]
    Environment=XDG_CONFIG_HOME=/foundry/caddy/config
    Environment=XDG_DATA_HOME=/foundry/caddy/data
    EOF
  - systemctl daemon-reload
  - systemctl start caddy
  - |
    cat > /etc/systemd/system/foundry.service << 'EOF'
    [Unit]
    Description=Foundry VTT
    After=network.target

    [Service]
    User=srv_foundry
    Group=srv_foundry
    ExecStart=/usr/bin/node /foundry/foundryvtt/main.js --dataPath=/foundry/foundrydata
    Restart=on-failure
    RestartSec=5

    [Install]
    WantedBy=multi-user.target
    EOF
  - systemctl daemon-reload
  - systemctl enable foundry
  - reboot
```

Why it looks the way it does:

- `overwrite: false`, twice, is what kept a rebuild from formatting the worlds away.
- `nofail` lets the server boot, and SSH work, when the data disk is missing.
- The `chown` runs on every rebuild because the system users can get new numeric IDs.
- Caddy is stopped before its config is linked and its state folders are redirected, so it
  reuses its certificates instead of requesting new ones on every rebuild.

## What to change for UpCloud

- **Device path.** `/dev/disk/azure/scsi1/lun0` does not exist here. Mount by filesystem
  label instead, such as `LABEL=foundry`, so the order disks are attached in does not matter.
- **A new disk is empty.** The old script expects the folders above to exist: its `chown`
  lines fail without them. Create them first, and only start Foundry once `main.js` is there.
- **The repository is public.** Nothing secret in cloud-init or in this folder.
- **IPv6 only.** Anything cloud-init downloads has to be reachable over IPv6. Check
  `dl.cloudsmith.io`, `deb.nodesource.com` and, for modules, GitHub. Otherwise the server
  needs a public IPv4.
- **Node.js.** The old script took the newest from NodeSource. Debian 13 has its own, older
  package with a smaller footprint; check which versions the Foundry release supports.
- **Firewall.** Open 80 and 443 in `firewall.tf` when Caddy is in place. The firewall is
  stateless: replies to the server's own UDP traffic need rules, replies to its TCP do not.

Agreed for the setup, but not built:

- A 20 GB standard `upcloud_storage` for `/foundry`, with `prevent_destroy`, attached
  through `storage_devices`. Changing its tier later replaces it.
- A nightly shutdown at 23:00 `Europe/Oslo`, as a systemd timer. The plan is billed only
  while the server runs.
- A small footprint with little disk I/O: `noatime` on both disks; journald with
  `Storage=volatile` and `RuntimeMaxUse=16M`; apt without recommended packages, kept
  packages or translations; `autoremove` and `clean` at the end; 1% reserved blocks on the
  system disk and 0% on the data disk. Optionally `lazytime,commit=60`, on the system disk only.
- A floating IPv4 before players are invited, as many have no IPv6.

## Good to know

- Changing `user_data`, `login` or `zone` on the server **replaces** it, with its system
  disk and its IPv6 address. Set up the data disk and cloud-init before there is anything
  on the system disk to lose.
- A replacement needs `allow_destroy` ticked in the workflow.
- `rpg.nygard.dev` is set by hand at the DNS host. It was a CNAME to Azure; here it is an
  `AAAA` record (and an `A` record once there is an IPv4). A name cannot have a CNAME and
  other records at once. `.dev` names are HTTPS only in browsers.
- cloud-init logs to `/var/log/cloud-init-output.log`; `cloud-init status --long` sums up.

## Getting the old data

The `foundrydata` disk is still in Azure, in `rg-nygdev-data`, outside Terraform, and is kept
for its history. Nothing says it has to be moved: a fresh Foundry install works without it.
To read it, attach it to a temporary VM made with a new SSH key, then copy with `rsync -a`
while Foundry is not running. Foundry may ask for its licence to be confirmed on a new server.
