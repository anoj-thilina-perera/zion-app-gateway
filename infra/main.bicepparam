using './main.bicep'

param appName = 'shop-gateway'
param planSku = 'B1'
param keyVaultName = 'my-vault'

// Every deployment replaces all app settings of the app with these.
param settings = {
  Gateway__RoutesFolder: '/home/gateway-routes'
  // A route uses it as {secret:ShopKey}.
  Secrets__ShopKey: '@Microsoft.KeyVault(SecretUri=https://my-vault.vault.azure.net/secrets/shop-key/)'
}
