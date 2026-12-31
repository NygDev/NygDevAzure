# Made by hand in the UpCloud control panel and described here from its export.
# The disk carries the Debian that was installed then: nothing here says which
# image it came from or which SSH key it got, so a disk created by an apply
# would be empty and would not boot.
resource "upcloud_storage" "debian-1cpu-4gb-no-svg1_Device_1" {
  size  = 10
  tier  = "standard"
  title = "debian-1cpu-4gb-no-svg1 Device 1"
  zone  = "no-svg1"
}

resource "upcloud_server" "debian-1cpu-4gb-no-svg1" {
  firewall = false
  hostname = "debian-1cpu-4gb-no-svg1"
  metadata = true
  title    = "debian-1cpu-4gb-no-svg1"
  zone     = "no-svg1"

  # Billed only while it runs; the disk is billed separately.
  plan = "CLOUDNATIVE-1xCPU-4GB"

  network_interface {
    ip_address_family = "IPv4"
    type              = "utility"
  }

  network_interface {
    ip_address_family = "IPv6"
    type              = "public"
  }

  storage_devices {
    address = "virtio"
    storage = upcloud_storage.debian-1cpu-4gb-no-svg1_Device_1.id
    type    = "disk"
  }
}
