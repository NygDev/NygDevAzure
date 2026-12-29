resource "azurerm_resource_group" "databases" {
  name     = var.db_resource_group
  location = var.location
  tags     = local.common_tags
}

resource "azurerm_cosmosdb_account" "db" {
  name                         = "nygdev-cosmos-db"
  location                     = azurerm_resource_group.databases.location
  resource_group_name          = azurerm_resource_group.databases.name
  kind                         = "GlobalDocumentDB"
  offer_type                   = "Standard"
  free_tier_enabled            = true
  local_authentication_enabled = false
  burst_capacity_enabled       = true

  capacity {
    total_throughput_limit = 1000
  }

  # Session rather than Eventual, and the gym logger is what asked for it.
  #
  # Per-request consistency can only be relaxed below the account default,
  # never strengthened above it, so an account on Eventual has no
  # read-your-own-writes guarantee available to any caller: log a set, re-read
  # the session, and the replica that answers may not have it yet. On a
  # single-region account Session costs nothing to buy — same RU as Eventual on
  # a read, unlike Bounded Staleness or Strong which are roughly double, and no
  # change to latency or availability with one region to be consistent across.
  #
  # It applies to `primary` too, harmlessly: the WHOOP sync reads its own
  # cursors back, which is exactly the read this strengthens.
  #
  # The app is still written not to need it — the client holds the state it
  # just wrote and the UI works off local state and deltas. This is what keeps
  # a *second* device, or a cold reload, from being shown a stale block.
  consistency_policy {
    consistency_level = "Session"
  }

  # Point-in-time restore to any moment in the last seven days, started from
  # the portal or the CLI. The default is a copy every four hours kept for
  # eight, restored only by a support request — thin cover for an API whose
  # block delete has no undo. The 7-day tier stores its backups for free; a
  # restore is charged by size. The 30-day tier is not free.
  #
  # One way: Azure does not turn continuous back into periodic, and azurerm
  # answers that edit by replacing the account and everything in it. Do not
  # remove this block or change its type.
  backup {
    type = "Continuous"
    tier = "Continuous7Days"
  }

  geo_location {
    location          = azurerm_resource_group.databases.location
    failover_priority = 0
  }

  tags = local.common_tags

  # Terraform refuses any plan that would destroy or replace this. The same
  # guard is on the database and every container, since losing any of the first four
  # loses the training log. It holds when Terraform Apply is run with
  # allow_destroy ticked, which switches off that workflow's own check.
  #
  # It goes with the block: delete the resource from this file and nothing
  # stops the destroy but the workflow's check.
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_cosmosdb_sql_database" "db" {
  name                = "db"
  resource_group_name = azurerm_resource_group.databases.name
  account_name        = azurerm_cosmosdb_account.db.name

  # Autoscale, 100–1000 RU/s shared by every container in db. 1000 is the
  # lowest max Cosmos allows and fits the account's total_throughput_limit.
  #
  # Switched from manual 1000 RU/s in the portal first: the provider does not
  # migrate between manual and autoscale itself, and a plan that wants to
  # replace this resource would take every container with it.
  autoscale_settings {
    max_throughput = 1000
  }

  # See the account above.
  lifecycle {
    prevent_destroy = true
  }
}

# Partitioned on /type: a document says what it is, and that is also what
# Cosmos routes on. Changing partition_key_paths is ForceNew — terraform would
# destroy and recreate the container, taking every document with it — so this
# value is not one to edit casually. Check `terraform plan` shows no
# replacement before applying.
resource "azurerm_cosmosdb_sql_container" "primary" {
  name                  = "primary"
  resource_group_name   = azurerm_resource_group.databases.name
  account_name          = azurerm_cosmosdb_account.db.name
  database_name         = azurerm_cosmosdb_sql_database.db.name
  partition_key_paths   = ["/type"]
  partition_key_version = 2

  # Indexed for exactly one query: the running dashboard reading the scored
  # runs out of the whoop_workout partition. Two paths, plus the partition
  # key, and nothing else.
  #
  # Opt-in rather than opt-out — /* excluded, the filter's own paths included —
  # because almost nothing in this container is ever filtered on. A WHOOP
  # record is stored field for field as WHOOP sends it, most of it properties
  # no query will ever mention; indexing all of them would be paid on every
  # record of every sync to earn nothing back. Under this policy a sync pays
  # for at most three properties per record, and the cursors only for /type.
  #
  # Adding a path here is what a new query needs. Without one Cosmos refuses
  # the filter outright rather than quietly scanning the partition, which is
  # the behaviour to want: a query that has outgrown the policy should say so
  # rather than get slower.
  #
  # This is an in-place update, not a replacement — Cosmos reindexes in the
  # background on spare throughput and keeps serving reads throughout.
  indexing_policy {
    indexing_mode = "consistent"

    included_path {
      path = "/sport_name/?"
    }

    included_path {
      path = "/score_state/?"
    }

    # The partition key. Every query here is scoped to one /type, but on a
    # 1000 RU/s account the WHOOP types share a physical partition, and the
    # partition key's own index is what keeps a query inside its logical
    # partition rather than touching its neighbours. One short string per
    # document to maintain; Azure Advisor flags its absence.
    included_path {
      path = "/type/?"
    }

    excluded_path {
      path = "/*"
    }

    # Cosmos writes this into the policy whether or not it is asked to.
    # Declaring it is what keeps `terraform plan` from reporting the same
    # drift on every run.
    excluded_path {
      path = "/\"_etag\"/?"
    }
  }

  # See the account above.
  lifecycle {
    prevent_destroy = true
  }
}

# The gym logger's container: one user's training block, sessions and sets.
# Document types told apart by /type — user, mesocycle, session, and the user's
# own day templates, exercise descriptions and favourites — with entries and
# sets embedded in the session rather than stored as documents of their own. GymStore in the api app is the only writer, and the only identity
# that can reach this container at all: api_cosmos in terraform/consumption.tf
# is scoped to it by name, and no other grant on the account includes it.
#
# Partitioned on /objectId, the caller's Entra object id off the validated
# token. That is the whole tenancy boundary — a caller who could name their own
# partition key could read anyone's training log — which is why the app takes
# it from the X-MS-CLIENT-PRINCIPAL headers Easy Auth populates and never from
# a request body. It is also ForceNew, as on primary: editing it
# destroys and recreates the container with everything in it.
resource "azurerm_cosmosdb_sql_container" "gym" {
  name                  = "gym"
  resource_group_name   = azurerm_resource_group.databases.name
  account_name          = azurerm_cosmosdb_account.db.name
  database_name         = azurerm_cosmosdb_sql_database.db.name
  partition_key_paths   = ["/objectId"]
  partition_key_version = 2

  # Was indexing_mode = "none", which is right for a container only ever point
  # read and wrong for this one: History and the block map both filter, and
  # under mode none Cosmos refuses a query outright rather than scanning.
  #
  # Opt-in, the same shape as primary — /* excluded, only what is filtered or
  # sorted on included:
  #
  #   SELECT c.id, c.week, c.dayIndex, c.status, c.entries FROM c
  #   WHERE c.type = 'session' AND c.mesoId = @mesoId
  #   ORDER BY c.id DESC
  #
  # The exclusion is doing more work here than the inclusions. /entries is the
  # bulk of a session document and is never filtered on, and an indexed path is
  # re-indexed on every patch — so excluding it is what keeps the per-tap set
  # write flat in the number of sets already logged. Under this policy a
  # set-tap indexes nothing at all.
  #
  # /id is deliberately absent, and cannot be added: Cosmos rejects a policy
  # that names it, with "the specified path '/id/?' could not be accepted
  # because it overrides system property 'id'". It is a system property with an
  # index of its own that the policy gets no say in — which is also why
  # excluding /* does not take it away, and why History's ORDER BY c.id DESC is
  # still served under this policy.
  #
  # There is no composite index either. Session ids are ISO dates, so
  # newest-first is a single-property sort; composite indexes are only required
  # for multi-property ORDER BY, which this shape avoids. Grouping into weeks
  # happens off the week field, client-side.
  #
  # This is an in-place update rather than a replacement: Cosmos reindexes in
  # the background on spare throughput and keeps serving reads throughout.
  indexing_policy {
    indexing_mode = "consistent"

    included_path {
      path = "/type/?"
    }

    included_path {
      path = "/mesoId/?"
    }

    # The partition key, for the same reason as /type on primary: it is what
    # keeps a query inside the caller's logical partition when several users'
    # partitions share a physical one.
    included_path {
      path = "/objectId/?"
    }

    excluded_path {
      path = "/*"
    }

    # Cosmos writes this into the policy whether or not it is asked to, the
    # same as on primary. Declaring it is what keeps `terraform plan`
    # from reporting the same drift on every run.
    excluded_path {
      path = "/\"_etag\"/?"
    }
  }

  # See the account above.
  lifecycle {
    prevent_destroy = true
  }
}

resource "azurerm_cosmosdb_sql_role_assignment" "my_user" {
  resource_group_name = azurerm_resource_group.databases.name
  account_name        = azurerm_cosmosdb_account.db.name
  role_definition_id  = "${azurerm_cosmosdb_account.db.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002"
  principal_id        = var.entra_owner_objectid
  scope               = azurerm_cosmosdb_account.db.id
}

# ---------------------------------------------------------------------------
# Azure SQL — Sweden Central
#
# Pinned to Sweden Central rather than var.location, because the Azure SQL
# Database free offer is not available in Norway East.
#
# The server and its firewall rules are managed here; the free-tier database
# inside it is created by hand and deliberately left unmanaged, so Terraform
# will neither create nor destroy it. Adding it here later means importing it
# rather than applying a new resource.
# ---------------------------------------------------------------------------

resource "azurerm_mssql_server" "nygdev" {
  name                = "sql-nygdev"
  resource_group_name = azurerm_resource_group.databases.name
  location            = "swedencentral"
  version             = "12.0"
  minimum_tls_version = "1.2"

  # Entra ID is the only way in — no SQL login/password to store or rotate,
  # so administrator_login/_password are deliberately absent. object_id is
  # what actually grants access; login_username is only the display label
  # Azure shows for the admin.
  azuread_administrator {
    login_username              = "nygdev-owner"
    object_id                   = var.entra_owner_objectid
    tenant_id                   = var.tenant_id
    azuread_authentication_only = true
  }

  tags = local.common_tags
}

# Home access for management/queries; nothing else reaches the server.
resource "azurerm_mssql_firewall_rule" "home" {
  name             = "home"
  server_id        = azurerm_mssql_server.nygdev.id
  start_ip_address = var.home_ip
  end_ip_address   = var.home_ip
}
