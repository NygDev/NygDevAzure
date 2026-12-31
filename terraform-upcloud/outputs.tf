output "server_id" {
  description = "UUID of the server"
  value       = upcloud_server.rpg.id
}

output "server_utility_ip" {
  description = "Address on the account's private utility network"
  value       = upcloud_server.rpg.network_interface[0].ip_address
}
