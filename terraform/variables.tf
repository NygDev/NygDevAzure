variable "subscription_id" {
  description = "Azure subscription ID"
  type        = string
  sensitive   = true
}

variable "location" {
  description = "Azure region for resources"
  type        = string
  default     = "norwayeast"
}

variable "home_ip" {
  description = "Home IP address for NSG rules"
  type        = string
  sensitive   = true
}

variable "ssh_public_key" {
  description = "SSH public key for VM access"
  type        = string
  sensitive   = true
}

variable "vm_name" {
  description = "Name of the virtual machine"
  type        = string
  default     = "rpg-vm"
}

variable "vm_size" {
  description = "Size of the virtual machine"
  type        = string
  default     = "Standard_B2s"
}

variable "rpg_public_ip" {
  description = "Whether the RPG VM has its public IP. Off while the server is not in use; rpg.nygard.dev needs its CNAME removed while off and restored when on"
  type        = bool
  default     = false
}

variable "admin_username" {
  description = "Admin username for the VM"
  type        = string
  sensitive   = true
}

variable "network_resource_group" {
  description = "Resource group containing network resources"
  type        = string
  default     = "rg-nygdev-network"
}

variable "vm_resource_group" {
  description = "Resource group for VM resources"
  type        = string
  default     = "rg-nygdev-vm"
}

variable "ubuntu_offer" {
  description = "Ubuntu image offer name"
  type        = string
  default     = "ubuntu-26_04-lts"
}

variable "db_resource_group" {
  description = "Free tier databases"
  type        = string
  default     = "rg-nygdev-db"
}

variable "cdn_resource_group" {
  description = "Resource group containing the nygdevcdn storage account"
  type        = string
  default     = "rg-nygdev-web"
}

variable "consumption_resource_group" {
  description = "Resource group for consumption-tier serverless resources (Function Apps, Logic Apps)"
  type        = string
  default     = "rg-nygdev-consumption"
}

variable "security_resource_group" {
  description = "Resource group for security resources (Key Vault, SSH keys)"
  type        = string
  default     = "rg-nygdev-security"
}

variable "web_resource_group" {
  description = "Resource group for web front-end resources (Static Web Apps)"
  type        = string
  default     = "rg-nygdev-web"
}

variable "entra_owner_objectid" {
  description = "Object ID of the Entra owner user"
  type        = string
  sensitive   = true
}

variable "tenant_id" {
  description = "Azure AD tenant ID"
  type        = string
  sensitive   = true
}

variable "whoop_client_id" {
  description = "Client ID of the WHOOP application registered in the WHOOP developer dashboard. Not a secret — it travels in the browser on every authorization redirect. Its client secret and the refresh token it mints live in the nygdev Key Vault as whoop-clientsecret and whoop-token."
  type        = string
  default     = "9a692aea-e2d9-414c-8324-9ae8d7e1e19b"
}

variable "whoop_scopes" {
  description = "Space-separated OAuth scopes to request at consent. Every one of these has to be enabled on the app in the WHOOP developer dashboard, or the consent screen refuses the whole request with invalid_scope — it permits a client only what it was registered for. offline is what makes WHOOP return a refresh token, so dropping it breaks renewal. Scopes are fixed at consent, so narrowing this list later means sending the user back through /api/whoop/authorize."
  type        = string
  default     = "offline read:profile read:body_measurement read:cycles read:recovery read:sleep read:workout"
}

variable "gymlog_client_id" {
  description = "Application (client) ID of the GymLog registration in Entra ID. The registration is created and owned by hand in the portal, not by this configuration: managing it here would mean granting the apply workflow's identity Microsoft Graph application permissions, which is a far wider grant than one app registration is worth. Not a secret — it travels in the browser on every sign-in. What terraform does with it is point Easy Auth on func-nygdev-api at it, so the app validates tokens minted for this registration and nothing else."
  type        = string
  default     = "f6922f08-71f3-492d-953d-a294fb5acf16"
}

variable "house_mcp_client_id" {
  description = "Application (client) ID of the House MCP registration in Entra ID, which stands for the server. Created by hand like GymLog; the steps are in mcp/README.md in the nygdevhouse repository. Not a secret."
  type        = string
  default     = "eb3f16fb-6ce8-450b-826c-f3d3fdf2c926"
}

variable "house_mcp_claude_client_id" {
  description = "Application (client) ID of the House MCP Claude registration, which Claude signs in as. Created by hand in the same steps. Not a secret."
  type        = string
  default     = "5504d8d8-c219-4787-bdd0-32d4f0710afc"
}

variable "house_mcp_members" {
  description = "Entra object IDs that may use the house MCP server besides the owner."
  type        = list(string)
  default     = []
}
