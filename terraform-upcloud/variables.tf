# This repository is public, so the value comes from the HOME_IPV6_PREFIX secret
# on the NygDevAzure environment and is never written here.
variable "home_ipv6_prefix" {
  description = "The /64 prefix of the home network, as its first four groups: 2001:db8:12:3400"
  type        = string
  sensitive   = true

  validation {
    condition     = can(regex("^([0-9a-fA-F]{1,4}:){3}[0-9a-fA-F]{1,4}$", var.home_ipv6_prefix))
    error_message = "HOME_IPV6_PREFIX must be exactly four groups, like 2001:db8:12:3400, without :: or /64."
  }
}
