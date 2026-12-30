# The house MCP server: Claude's way to facts about the house, its tasks and its
# budget. The code and the facts live in the private TheodorNygard/nygdevhouse
# repository, under mcp/, which also deploys it. This file creates the app, its
# identity, its Cosmos container and the sign-in in front of it.

locals {
  # Who may use it. Easy Auth checks this list, and the app checks it again.
  house_mcp_users = distinct(concat([var.entra_owner_objectid], var.house_mcp_members))
}

# Notes, tasks, expenses and budgets for one household, told apart by /type.
#
# Only the partition key is indexed. The app reads a whole type at a time and
# filters in memory, which stays cheap at a household's few hundred documents.
resource "azurerm_cosmosdb_sql_container" "house" {
  name                  = "house"
  resource_group_name   = azurerm_resource_group.databases.name
  account_name          = azurerm_cosmosdb_account.db.name
  database_name         = azurerm_cosmosdb_sql_database.db.name
  partition_key_paths   = ["/type"]
  partition_key_version = 2

  indexing_policy {
    indexing_mode = "consistent"

    included_path {
      path = "/type/?"
    }

    excluded_path {
      path = "/*"
    }

    # Cosmos adds this itself; declaring it keeps the plan free of drift.
    excluded_path {
      path = "/\"_etag\"/?"
    }
  }

  # As on the account and the other containers in db.tf.
  lifecycle {
    prevent_destroy = true
  }
}

# Flex Consumption allows one app per plan. An idle plan costs nothing.
resource "azurerm_service_plan" "flex_house" {
  name                = "asp-nygdev-flex-house"
  resource_group_name = azurerm_resource_group.consumption.name
  location            = azurerm_resource_group.consumption.location
  os_type             = "Linux"
  sku_name            = "FC1"
  tags                = local.common_tags
}

resource "azurerm_storage_container" "house" {
  name                  = "house-deploy"
  storage_account_id    = azurerm_storage_account.consumption.id
  container_access_type = "private"
}

resource "azurerm_user_assigned_identity" "house" {
  name                = "id-nygdev-house"
  resource_group_name = azurerm_resource_group.consumption.name
  location            = azurerm_resource_group.consumption.location
  tags                = local.common_tags
}

# Read and write on db/house and nothing else, as for the other two apps.
resource "azurerm_cosmosdb_sql_role_assignment" "house_cosmos" {
  resource_group_name = azurerm_resource_group.databases.name
  account_name        = azurerm_cosmosdb_account.db.name
  role_definition_id  = "${azurerm_cosmosdb_account.db.id}/sqlRoleDefinitions/00000000-0000-0000-0000-000000000002"
  principal_id        = azurerm_user_assigned_identity.house.principal_id
  scope               = "${azurerm_cosmosdb_account.db.id}/dbs/${azurerm_cosmosdb_sql_database.db.name}/colls/${azurerm_cosmosdb_sql_container.house.name}"
}

# Claude reaches it at mcp.hus.nygard.dev. The custom domain is a manual step, as
# for the sites in staticsites.tf: the records at the DNS host, then the domain
# and its free certificate on the app in the portal. The steps are in
# mcp/README.md in the nygdevhouse repository. Replacing this resource loses the
# domain, so it would have to be added again.
resource "azurerm_function_app_flex_consumption" "house" {
  name                = "func-nygdev-house"
  resource_group_name = azurerm_resource_group.consumption.name
  location            = azurerm_resource_group.consumption.location
  service_plan_id     = azurerm_service_plan.flex_house.id

  storage_container_type      = "blobContainer"
  storage_container_endpoint  = "${azurerm_storage_account.consumption.primary_blob_endpoint}${azurerm_storage_container.house.name}"
  storage_authentication_type = "StorageAccountConnectionString"
  storage_access_key          = azurerm_storage_account.consumption.primary_access_key

  runtime_name    = "dotnet-isolated"
  runtime_version = "11.0"

  instance_memory_in_mb  = 512
  maximum_instance_count = 1

  identity {
    type         = "UserAssigned"
    identity_ids = [azurerm_user_assigned_identity.house.id]
  }

  app_settings = {
    APPLICATIONINSIGHTS_CONNECTION_STRING = azurerm_application_insights.consumption.connection_string
    COSMOS_ENDPOINT                       = azurerm_cosmosdb_account.db.endpoint
    MANAGED_IDENTITY_CLIENT_ID            = azurerm_user_assigned_identity.house.client_id
    HOUSE_ALLOWED_USERS                   = join(",", local.house_mcp_users)

    # The tenant check, which Azure exposes only as an app setting. See
    # func-nygdev-api in consumption.tf.
    WEBSITE_AUTH_AAD_ALLOWED_TENANTS = var.tenant_id

    # Makes Easy Auth publish the protected resource metadata MCP clients use to
    # find the sign-in, and point to it from its 401. In preview.
    WEBSITE_AUTH_PRM_DEFAULT_WITH_SCOPES = "api://${var.house_mcp_client_id}/user_impersonation"
  }

  # No CORS: Claude calls from its servers, not from a browser.
  site_config {}

  # The lock on the MCP endpoint. The app's host.json switches off the function
  # key the endpoint would otherwise want, because Claude signs in with OAuth and
  # can't send one. Don't turn auth_enabled off: the app then refuses every tool
  # call, since nothing would vouch for the caller.
  auth_settings_v2 {
    auth_enabled           = true
    require_authentication = true
    unauthenticated_action = "Return401"
    require_https          = true

    active_directory_v2 {
      client_id            = var.house_mcp_client_id
      tenant_auth_endpoint = "https://login.microsoftonline.com/${var.tenant_id}/v2.0"

      # The registration issues v2.0 tokens, whose audience is the client id.
      allowed_audiences = [
        var.house_mcp_client_id,
        "api://${var.house_mcp_client_id}",
      ]

      # Claude signs in as a registration of its own, with that one's id and
      # secret. Entra won't renew a token that an app holds for itself
      # (AADSTS90009), so with a single registration Claude would have to be
      # reconnected about every hour.
      allowed_applications = [var.house_mcp_claude_client_id]
      allowed_identities   = local.house_mcp_users
    }

    login {
      token_store_enabled = false
    }
  }

  tags = local.common_tags

  lifecycle {
    # Values the platform manages; see the apps in consumption.tf.
    ignore_changes = [
      app_settings["APPLICATIONINSIGHTS_CONNECTION_STRING"],
      site_config[0].application_insights_connection_string,
      tags["hidden-link: /app-insights-resource-id"],
    ]
  }
}
