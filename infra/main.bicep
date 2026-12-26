targetScope = 'resourceGroup'

@description('Name of the gateway web app.')
param appName string

@description('Region for the web app and a new plan.')
param location string = resourceGroup().location

@description('Resource ID of an existing App Service plan, also in another resource group. Leave empty to make a new Linux plan.')
param planId string = ''

@description('Size of a new plan. Ignored when planId is set.')
@allowed(['F1', 'B1', 'B2', 'B3', 'S1', 'P0v3', 'P1v3'])
param planSku string = 'B1'

@description('Keep the app running when it has no requests. Set it to false when planId is a Free or Shared plan, because they do not offer it.')
param alwaysOn bool = planSku != 'F1'

@description('App settings for the gateway, such as Gateway__AdminHost. Every deployment replaces all app settings of the app with these.')
param settings object = {}

@description('Name of a Key Vault in the same resource group whose secrets the app may read. Leave empty for no Key Vault access.')
param keyVaultName string = ''

var keyVaultSecretsUserRoleId = '4633458b-17de-408a-b875-0445c86b69e6'
var hasKeyVault = !empty(keyVaultName)

resource plan 'Microsoft.Web/serverfarms@2023-12-01' = if (empty(planId)) {
  name: '${appName}-plan'
  location: location
  kind: 'linux'
  sku: {
    name: planSku
  }
  properties: {
    reserved: true
  }
}

resource app 'Microsoft.Web/sites@2023-12-01' = {
  name: appName
  location: location
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: empty(planId) ? plan.id : planId
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      appCommandLine: 'dotnet Zion.AppGateway.dll'
      alwaysOn: alwaysOn
      webSocketsEnabled: true
      http20Enabled: true
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
      ftpsState: 'Disabled'
      healthCheckPath: '/healthz'
    }
  }
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = if (hasKeyVault) {
  name: hasKeyVault ? keyVaultName : 'none' // Azure also reads the name when there is no vault, and it can't be empty.
}

resource vaultRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (hasKeyVault) {
  name: guid(vault.id, app.id, keyVaultSecretsUserRoleId)
  scope: vault
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRoleId)
    principalId: app.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// After the role assignment, so the app may already read the secrets that its settings name.
resource appSettings 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: app
  name: 'appsettings'
  properties: settings
  dependsOn: [
    vaultRoleAssignment
  ]
}

output hostName string = app.properties.defaultHostName
output principalId string = app.identity.principalId
