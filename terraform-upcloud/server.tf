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

  # The public half of the key kept in Bitwarden, also saved in the UpCloud
  # account as "BitWarden"; the provider cannot read it from there. Changing
  # anything in this block replaces the server.
  login {
    user            = "admthenyg"
    keys            = ["ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAID49h5mvPQdVQ7POFueqLTJfSXh9+kKnQEGzH0WhGO6N"]
    create_password = false
  }
}
