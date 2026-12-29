# Resource group for network resources
resource "azurerm_resource_group" "network" {
  name     = var.network_resource_group
  location = var.location
  tags     = local.common_tags
}

# Public IP. Only exists while var.rpg_public_ip is true: a static address is
# billed whether or not the VM behind it is running.
resource "azurerm_public_ip" "foundry" {
  count = var.rpg_public_ip ? 1 : 0

  name                = "rpg-pip"
  location            = azurerm_resource_group.network.location
  resource_group_name = azurerm_resource_group.network.name
  allocation_method   = "Static"
  domain_name_label   = "rpg"
  tags                = local.common_tags

  # Azure refuses to delete an address a NIC still holds. This orders the
  # delete after the NIC update that lets go of it.
  lifecycle {
    create_before_destroy = true
  }
}

# Network Security Group
resource "azurerm_network_security_group" "nygdev" {
  name                = "nygdev-nsg"
  location            = azurerm_resource_group.network.location
  resource_group_name = azurerm_resource_group.network.name

  security_rule {
    name                       = "WebHosting"
    priority                   = 100
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "Tcp"
    source_port_range          = "*"
    destination_port_ranges    = ["80", "443"]
    source_address_prefix      = "*"
    destination_address_prefix = "*"
  }

  security_rule {
    name                       = "L69"
    priority                   = 101
    direction                  = "Inbound"
    access                     = "Allow"
    protocol                   = "*"
    source_port_range          = "*"
    destination_port_ranges    = ["22", "30000", "30001"]
    source_address_prefix      = var.home_ip
    destination_address_prefix = "*"
  }

  tags = local.common_tags
}

# Virtual Network
resource "azurerm_virtual_network" "nygdev" {
  name                = "nygdev-vnet"
  location            = azurerm_resource_group.network.location
  resource_group_name = azurerm_resource_group.network.name
  address_space       = ["10.0.0.0/24"]
  tags                = local.common_tags
}

# Subnet
resource "azurerm_subnet" "rpg" {
  name                 = "rpg-snet"
  resource_group_name  = azurerm_resource_group.network.name
  virtual_network_name = azurerm_virtual_network.nygdev.name
  address_prefixes     = ["10.0.0.0/29"]
}

# Associate NSG with Subnet
resource "azurerm_subnet_network_security_group_association" "rpg" {
  subnet_id                 = azurerm_subnet.rpg.id
  network_security_group_id = azurerm_network_security_group.nygdev.id
}