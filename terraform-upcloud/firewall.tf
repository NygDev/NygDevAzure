locals {
  home_cidr = "${var.home_ipv6_prefix}::/64"

  # UpCloud's resolvers: https://upcloud.com/docs/guides/dns-servers/
  dns_servers = {
    "94.237.127.9"    = "IPv4"
    "94.237.40.9"     = "IPv4"
    "2a04:3540:53::1" = "IPv6"
    "2a04:3544:53::1" = "IPv6"
  }

  dns_replies = flatten([
    for address, family in local.dns_servers : [
      for protocol in ["udp", "tcp"] : {
        address  = address
        family   = family
        protocol = protocol
      }
    ]
  ])
}

# Filters the public and utility interfaces. The first rule that matches wins.
#
# It is stateless: replies to the server's own TCP connections get through, but
# replies to its UDP and ICMP traffic need rules of their own, hence DNS and NTP.
resource "upcloud_firewall_rules" "rpg" {
  server_id = upcloud_server.debian-1cpu-4gb-no-svg1.id

  # The whole /64, as a PC changes its own IPv6 address within it.
  firewall_rule {
    comment                = "SSH from home"
    action                 = "accept"
    direction              = "in"
    family                 = "IPv6"
    protocol               = "tcp"
    source_address_start   = cidrhost(local.home_cidr, 0)
    source_address_end     = cidrhost(local.home_cidr, -1)
    destination_port_start = "22"
    destination_port_end   = "22"
  }

  # IPv6 relies on ICMP, among other things to find the largest packet size.
  firewall_rule {
    comment   = "ICMP over IPv6"
    action    = "accept"
    direction = "in"
    family    = "IPv6"
    protocol  = "icmp"
  }

  dynamic "firewall_rule" {
    for_each = local.dns_replies

    content {
      comment              = "DNS replies"
      action               = "accept"
      direction            = "in"
      family               = firewall_rule.value.family
      protocol             = firewall_rule.value.protocol
      source_address_start = firewall_rule.value.address
      source_address_end   = firewall_rule.value.address
      source_port_start    = "53"
      source_port_end      = "53"
    }
  }

  firewall_rule {
    comment           = "Time sync replies"
    action            = "accept"
    direction         = "in"
    family            = "IPv6"
    protocol          = "udp"
    source_port_start = "123"
    source_port_end   = "123"
  }

  # The default rules, which have to come last.
  firewall_rule {
    action    = "drop"
    direction = "in"
  }

  firewall_rule {
    action    = "accept"
    direction = "out"
  }
}
