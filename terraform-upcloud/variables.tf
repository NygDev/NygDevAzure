variable "zone" {
  description = "UpCloud zone. no-svg1 is Stavanger"
  type        = string
  default     = "no-svg1"
}

variable "server_name" {
  description = "Hostname and title of the server"
  type        = string
  default     = "rpg-vm"
}

variable "server_plan" {
  description = "Server plan. STARTER plans are billed even while the server is stopped; CLOUDNATIVE plans only while it runs, with storage billed separately"
  type        = string
  default     = "STARTER-1xCPU-1GB"
}

variable "os_template" {
  description = "Title of the public OS template"
  type        = string
  default     = "Debian GNU/Linux 13 (Trixie)"
}

variable "os_disk_gb" {
  description = "Size of the OS disk. 10 is what STARTER-1xCPU-1GB includes; more is billed on top"
  type        = number
  default     = 10
}

variable "admin_username" {
  description = "Admin username for the server"
  type        = string
  sensitive   = true
}

variable "ssh_public_key" {
  description = "SSH public key for server access"
  type        = string
  sensitive   = true
}
