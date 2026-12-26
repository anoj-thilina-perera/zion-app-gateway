using './main.bicep'

param appName = 'shop-gateway'
param planSku = 'B1'
param keyVaultName = 'my-vault'

// Every deployment replaces all app settings of the app with these.
param settings = {
  Gateway__RoutesFolder: '/home/gateway-routes'
  // Works only if a route file has the route shopPricesDev with a transform that sets a header.
  ReverseProxy__Routes__shopPricesDev__Transforms__0__Set: '@Microsoft.KeyVault(SecretUri=https://my-vault.vault.azure.net/secrets/shop-key/)'
}
