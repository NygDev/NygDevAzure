output "server_id" {
  description = "UUID of the server"
  value       = upcloud_server.debian-1cpu-4gb-no-svg1.id
}

output "server_utility_ipv4" {
  description = "Address on the account's private utility network"
  value       = upcloud_server.debian-1cpu-4gb-no-svg1.network_interface[0].ip_address
}

output "server_public_ipv6" {
  description = "Public IPv6 address"
  value       = upcloud_server.debian-1cpu-4gb-no-svg1.network_interface[1].ip_address
}
