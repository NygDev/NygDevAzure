resource "upcloud_server" "rpg" {
  hostname = var.server_name
  title    = var.server_name
  zone     = var.zone
  plan     = var.server_plan

  # The cloud-init based templates read the login below from here.
  metadata = true

  template {
    storage = var.os_template
    size    = var.os_disk_gb
    tier    = "standard"
    title   = "${var.server_name}-osdisk"
  }

  # The account's private utility network, and nothing else: no public IPv4 or
  # IPv6, so neither SSH from home nor apt works yet. Either needs a public
  # interface here, or an SDN network with a NAT gateway for outbound only.
  network_interface {
    type = "utility"
  }

  login {
    user            = var.admin_username
    keys            = [var.ssh_public_key]
    create_password = false
  }

  labels = {
    managed_by  = "terraform"
    environment = "personal"
  }
}
