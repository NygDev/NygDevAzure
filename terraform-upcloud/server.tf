resource "upcloud_server" "debian-1cpu-4gb-no-svg1" {
  firewall = false
  hostname = "debian-1cpu-4gb-no-svg1"
  title    = "debian-1cpu-4gb-no-svg1"
  zone     = "no-svg1"

  # Billed only while it runs; the disk is billed separately.
  plan = "CLOUDNATIVE-1xCPU-4GB"

  # The cloud-init based templates read the login below from here.
  metadata = true

  # The OS disk, created from the template and deleted with the server.
  template {
    storage = "Debian GNU/Linux 13 (Trixie)"
    title   = "debian-1cpu-4gb-no-svg1 Device 1"
    address = "virtio"
    size    = 10
    tier    = "standard"
  }

  network_interface {
    ip_address_family = "IPv4"
    type              = "utility"
  }

  # Reachable from the whole internet, as the firewall is off.
  network_interface {
    ip_address_family = "IPv6"
    type              = "public"
  }

  login {
    user            = var.admin_username
    keys            = [var.ssh_public_key]
    create_password = false
  }
}
