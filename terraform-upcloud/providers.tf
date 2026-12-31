terraform {
  required_version = ">= 1.9"

  required_providers {
    # A floor, not a pin, and no lock file, as in terraform/providers.tf.
    upcloud = {
      source  = "UpCloudLtd/upcloud"
      version = ">= 5.53"
    }
  }

  # State stays in Azure, beside the main configuration's but under its own
  # key: a problem with one cloud then never blocks an apply on the other.
  backend "azurerm" {
    resource_group_name  = "rg-nygdev-data"
    storage_account_name = "nygdevtfstate"
    container_name       = "tfstate"
    key                  = "upcloud-infrastructure.tfstate"
    use_azuread_auth     = true
  }
}

# Authenticates with an API token from UPCLOUD_TOKEN, which
# terraform-upcloud-apply.yml takes from the GitHub secret of that name.
provider "upcloud" {}
