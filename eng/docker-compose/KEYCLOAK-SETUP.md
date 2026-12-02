# Keycloak developer setup

The purpose of this document is to provide the basic steps for configuring
Keycloak locally using docker-compose.

> [!NOTE]
> To remove a Keycloak client that a failed API client creation left behind, see
> [Configuration Service: identity-provider clients left behind by failed provisioning](../../docs/OPERATIONS.md#configuration-service-identity-provider-clients-left-behind-by-failed-provisioning).

> [!WARNING]
> **NOT FOR PRODUCTION USE!** This configuration contains default
> passwords that are exposed within the repository and should never be used in
> real-world scenarios. Please exercise extreme caution!

## Keycloak setup steps

1. Create a `.env` file. The `.env.example` is a good starting point

2. You have two options to set up the Keycloak container: either use the
   `keycloak.compose.yml` Docker Compose file or run the `start-keycloak.ps1` script.

    ```pwsh
    ./start-keycloak.ps1
    ```

    ![Start Keycloak](./images/image-12.png)

3. After executing either of the two commands, you can verify that Keycloak is
   up and running with `docker ps` (or in Docker Desktop, if installed).

    ![Keycloak setup in docker](./images/image-13.png)

4. The Keycloak console can be accessed on: <http://localhost:8045/>

5. On this page, provide your username (admin) and password (admin)

    ![Keycloak login page](./images/image-2.png)

6. Once authenticated, you will enter the settings

    ![Default realm page](./images/image-14.png)

## Scripted Keycloak Setup

> [!NOTE]
> See [Manual Keycloak Setup](#appendix-manual-keycloak-setup) below if you are
> interested in the instructions for setting up Keycloak via the user interface.

Run `setup-keycloak.ps1` to automate setup of the Keycloak realm, roles, scopes,
and initial client. On Keycloak 26.8.2 and later, the script assigns the built-in
`kc-admin-api` default client scope when it creates the Configuration Service's
realm administrator. For an existing Configuration Service client, open **Clients**
→ the configured `IdentitySettings:ClientId` → **Client scopes** → **Add client scope**.
Select `kc-admin-api`, assign it as **Default**, and request a fresh token.
Only clients that call the Keycloak Admin REST API need this scope.

## Time to update Configuration Service appsettings

1. Copy your client secret
2. Make sure you're in the edfi realm
3. Click Clients in the left sidebar
4. Select `DmsConfigurationService`
5. Click Credentials
6. Copy the Client secret
7. Update Configuration Service IdentitySettings section on appsettings.json:

   ```js
    ConfigServiceRole: "cms-client" (Service realm role created earlier)
    ClientRole: "dms-client",
    Authority: "http://your-keycloak-url:port/realms/<your-realm>"
    IdentityServer: "http://your-keycloak-url:port"
    Realm: "edfi"(your realm)
    ClientId: "DmsConfigurationService"
    ClientSecret: <value-you-copied>
    RoleClaimType: "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"
    Leave the rest as-is
   ```

   Keep the copied client secret aligned with the Configuration Service `IdentitySettings:ClientSecretValidation`
   settings. If you customize `MinimumLength` or `MaximumLength`, configure
   Keycloak so the secret you generate or assign falls within the same range.

    > [!NOTE]
    > To test the connect/register endpoint, make sure the AllowRegistration flag
    > is set to true in the IdentitySettings.

    After updating the IdentitySettings values, you can use the connect/register
    endpoint to register the client. To retrieve the access token, use the
    connect/token endpoint.

    ```js
    // connect/register sample request payload
    {    
    "clientId":"CSClientApp",
    "clientSecret":"ValidClientSecret1234567890!Abcd",
    "displayName":"CSClientApp"
    }
    
    // connect/token sample request payload
    {    
    "clientId":"CSClientApp",
    "clientSecret":"ValidClientSecret1234567890!Abcd"
    }
    ```

## Token revocation through the Configuration Service

With `AppSettings:IdentityProvider = keycloak`, `POST /connect/revoke` on the Configuration
Service revokes at Keycloak. Before delegating, the Configuration Service reads the caller's client definition
through the Keycloak Admin REST API to confirm the caller is a confidential, non-bearer-only
client (Keycloak itself accepts a public client without checking any secret). The behaviour
and response contract are described in
[CS-AUTH.md § Token revocation](../../reference/design/configuration-service/CS-AUTH.md#token-revocation).
Keycloak needs the following for this to work:

- **`view-clients` for the Configuration Service client.** The client-type read uses the
  Configuration Service's own credentials (`IdentitySettings:ClientId` /
  `IdentitySettings:ClientSecret`), so its service account needs the `realm-management`
  client role `view-clients`. The `realm-admin` role that `setup-keycloak.ps1` assigns to
  `DmsConfigurationService` (and that the manual setup above assigns) includes it. If you
  grant the service account narrower roles, include `view-clients`. Without it, every
  revocation is answered `503 temporarily_unavailable`, and the Configuration Service log says the
  Configuration Service client lacks permission to read clients in the realm.
- **Confidential clients.** Only a confidential client (`Client authentication` on) can
  revoke. Public and bearer-only clients are refused with `invalid_client`.
- **TLS and `sslRequired`.** The Configuration Service sends the caller's client secret and the token to the base
  URL derived from `IdentitySettings:Authority` (everything before `/realms/`). Outside
  local development that must be an `https` URL. The local Docker stack uses
  `http://dms-keycloak:8080` on the Docker network, which works because the realm's
  `Require SSL` setting (`sslRequired`) is `external requests` (the default; private
  addresses may use HTTP). With `all requests`, Keycloak answers every plain-HTTP revocation
  `403` "HTTPS required", and the Configuration Service answers `503`. The Configuration Service does not follow redirects on the
  revocation request, so the base URL must be one Keycloak answers on directly: a redirect,
  an HTTP-to-HTTPS redirect included, is answered `503`.
- **Timeouts.** The client-type read, the revocation request and the reading of an error
  response each get their own `AppSettings:TokenRequestTimeoutSeconds` window, so a slow
  Keycloak can hold a revocation for up to three times that setting before the Configuration Service answers `503`.
- **Changing the Keycloak image.** The Configuration Service recognises Keycloak's answer for another client's token
  by its exact text (`400 invalid_request` "Unmatching clients") and answers it `200`. After
  changing the image, rerun `KeycloakRevocationCharacterizationTests` (Configuration Service E2E, Keycloak
  stack) and confirm that answer is unchanged; if the text changed, revoking another client's
  token is answered `400` instead of `200`.

### Confirming a revocation at Keycloak

A `200 OK` from `/connect/revoke` does not prove the token was revoked (RFC 7009 answers `200` for unknown and foreign tokens too).
Configuration Service `/connect/introspect`, authenticated as the token's owner, passes the owner's credentials to Keycloak and describes only the owner's access tokens, so it is subject to the audience rule below and cannot observe a public client's or a refresh token.
Every client the Configuration Service creates, and every client `setup-keycloak.ps1` creates, already carries an audience mapper for itself, so the owner of an access token whose `aud` contains its own client id can confirm there.
A client created by an earlier version of the Configuration Service gains that mapper from its next update through `PUT /v3/apiClients/{id}` or `PUT /v3/vendors/{id}` (every API client of the vendor's applications), but not from a credential reset (see [CS-AUTH.md § Token introspection](../../reference/design/configuration-service/CS-AUTH.md#token-introspection)), unless it already has an OpenID Connect mapper named `Client's own audience` that does not put it into its own access tokens: the update leaves that mapper unchanged and logs a Warning.
Run again for a client that already exists, such as `DmsConfigurationService`, `setup-keycloak.ps1` adds the mapper to that client when no mapper already gives it its own audience and changes nothing else; when the client has a conflicting OpenID Connect `Client's own audience` mapper, the script leaves it unchanged and warns that the client was not repaired.
The script reaches only the client it is run for, not the other clients the Configuration Service manages.
Only tokens issued after the mapper is added carry the audience: on Keycloak 26.6.2 or later, a live token issued before then is still answered `active:false` to its owner, so request a new token.
On Keycloak 26.6.2 or later, add the mapper yourself to a client that none of those updates or script runs will reach, or to one that kept such a mapper, with the steps below, using the client itself as both the observed and the introspecting client and, when `Client's own audience` is taken, another mapper name.
For a client the Configuration Service manages, put the mapper in the client's own `<client>-dedicated` scope: its next `PUT /v3/apiClients/{id}`, or a `PUT /v3/applications/{id}` that synchronizes that client because the change affects it or it is already pending, removes every default client scope other than its claim set's, the realm's default scopes and the service-account scope.
Otherwise confirm through Keycloak's introspection endpoint, `POST http://localhost:8045/realms/edfi/protocol/openid-connect/token/introspect`, with `token=<the token>` and the credentials of a **confidential** client:

- Introspect access tokens with a client that is in the token's audience (`aud`).
  From Keycloak 26.6.2 (the Red Hat build of Keycloak 26.4.12, per its 26.4 migration guide; observed on 26.7.5, not on 26.1.4), any other client is answered `active:false` for a live token.
  Keycloak's opt-outs from this check (the server option `allow-token-introspection-without-audience-check` and the client setting *Allow token introspection without audience check*) are deprecated and not recommended ([Migrating to 26.6.2](https://www.keycloak.org/docs/latest/upgrading/index.html#migrating-to-26-6-2)).
  The mapper goes on the clients whose tokens you observe, not on the introspecting client:

  1. Create a client scope (or use each observed client's `<client>-dedicated` scope) and
     add an `Audience` mapper by configuration, with *Included Client Audience* set to the
     introspecting client and *Add to access token* and *Add to token introspection* on.
  2. Assign that client scope as a **Default** scope to every client whose tokens you need
     to observe.
  3. Request new tokens. Only tokens issued after the change carry the audience; a token
     issued before it keeps its original `aud` and still answers `active:false`.

  The Configuration Service end-to-end tests set up their observer client the same way (a per-run client
  scope with an audience mapper for the observer, assigned as a default scope to the
  observed clients).
- Introspect refresh tokens with the client they were issued to, passing
  `token_type_hint=refresh_token`.
- A public client cannot introspect (`403` "Client not allowed."); observe its tokens with a
  confidential client.

A revoked token reports `active:false`. The Configuration Service and DMS validate Keycloak tokens locally, so they
keep accepting a revoked token until it expires (plus their clock skew).

## Shutting down the Keycloak container

If you want to shut down the container you can use the -d parameter and if you
want to remove the volume, add the -v parameter.

```pwsh
# Stop keykloack, keeping volume
./start-keycloak.ps1 - d

# Stop keykloack and delete volume
./start-keycloak.ps1 -d -v
```

## Appendix: Manual Keycloak Setup

### Creating a New Realm

 1. In the top-left corner, select the dropdown labeled `master` (or whatever
    the default realm is called).

    ![Create realm](./images/image-4.png)

 2. Click "Create Realm" to create a new one.

 3. Enter a unique Realm Name (e.g., edfi) and click "Enabled", then click
    "Create".

    ![Realm setup](./images/image-5.png)

 4. Now home screen will show the newly created realm

    ![Created edfi realm](./images/image-6.png)

### Configuring service specific realm roles

 1. From the left menu, select Realm roles.
 2. Click Create role
 3. Enter a Role Name (`cms-client`) and Description
 4. Click Save

### Creating a Configuration Service Client

> [!NOTE]
> Make sure you are in edfi realm

1. From the left menu, select Clients.
2. Click Create client to add a new client.

    ![Create new client](./images/image-7.png)

3. In General settings, make sure to select OpenID Connect for Client type and
   enter the Client ID (`DmsConfigurationService`). This will be the identifier
   for your application.

    ![Client general settings](./images/image-8.png)

4. In Capability config, enable `Client authentication`, `Authorization`, in
   Authentication Flow section select `Standard flow` and `Direct access grants`

    ![Client capability settings](./images/image-9.png)

5. In Login settings, enter the Root URL of your application (e.g.,
   <http://localhost:5126>)

    ![Client login settings](./images/image-10.png)

6. Click Save

    ![Client successfully created](./images/image-11.png)

7. Once the client is created, you will be directed to the `Client details` page,
   where you can view the client information.

8. Assigning the 'realm admin' role to the created client
   (`DmsConfigurationService`) is a necessary step. In the `Client details`
   page, go to the `Service account roles` tab, click Assign role, select 'realm
   admin', and then click Assign. This will authorize the client to manage the
   realm.

    ![Service accounts roles tab](./images/image-15.png)

    ![Realm admin role assignment](./images/image-16.png)

9. On Keycloak 26.8.2 and later, assign the built-in `kc-admin-api` default client
   scope to this client as described under [Scripted Keycloak Setup](#scripted-keycloak-setup).

### DMS client setup in Keycloak

Please refer "Creating a Configuration Service Client" section above

1. You can provide any valid Client ID and Name when creating your client.
2. After creating the client, Keycloak will automatically generate a secret for
   you. Make sure to store this for later use and confirm its length matches the
   Configuration Service `IdentitySettings:ClientSecretValidation` minimum/maximum settings.
3. Follow the section titled "Configuring service-specific realm roles" to
   create a role specific to your service (e.g., dms-client for a DMS-specific
   role).
4. Once you have created the role, assign it to your client by navigating to the
   `Service Account Roles` tab under the client settings.

   ![DMS specific client creation](./images/image-17.png)

   ![Assign role to DMS client](./images/image-18.png)

5. After assigning the role, you need to create a mapper to map the role to a
 token claim.

   1. Navigate to the Client Scopes tab, click on the `<your-client-name>-dedicated`scope
    ![Update client scope](./images/image-19.png)
    ![Dedicated scope](./images/image-20.png)
   2. Click on `Add mapper` `By configuration`, then select "User Realm Role" mapper.
    ![Add mapper](./images/image-21.png)
   3. Enter the following details for the role mapper:
      > [!NOTE]
      > For the `Token Claim Name`, use:
      > <http://schemas\.microsoft\.com/ws/2008/06/identity/claims/role>
    ![Mapper settings](./images/image-22.png)
   4. Save the mapper configuration.
6. Creating and assigning a ClaimSet scope

   1. Navigate to Client scopes, then click `Create client scope`
   2. Enter a Name for the client scope (the name should match the ClaimSet name
      you want to use). Set the Type to `Default`, and check the option for
      `Include in token scope`. Finally, click Save to create the client scope.
   3. To add the client scope to the DMS client you created, follow these steps:

      1. Select the client to which you want to assign the claim set scope.
      2. Go to the Client Scopes tab and click `Add Client Scope`.
      3. Choose the scope you want to assign from the list, then click `Add
         (Default)` to complete the assignment.

7. Creating and assigning the custom claims to DMS client
      1. To create a custom `namespacePrefixes` claim, select the client you
         want to assign the custom claim.
      2. Navigate to the Client Scopes tab, click on the
         `<your-client-name>-dedicated`scope.
      3. Click on `Add mapper` `By configuration`, then select "Hardcoded claim"
         mapper.
      4. Enter the following details for the custom claim mapper:

         | Parameter                     | Value                      |
         | ----------------------------- | -------------------------- |
         | Name                          | `namespacePrefixes`        |
         | Token CLaim Name              | `namespacePrefixes`        |
         | Claim value                   | example: `uri://ed-fi.org` |
         | Claim JSON type               | string                     |
         | Add to ID token               | on                         |
         | Add to access token           | on                         |
         | Add to lightweight...         | off                        |
         | Add to userinfo               | on                         |
         | Add to access token response  | off                        |
         | Add to to token introspection | on                         |

      5. Save the mapper configuration. The decoded token will appear as follows.

         <details>
         <summary>Sample decoded JWT</summary>

         > [!TIP]
         > Look carefully at the `scope`, and look for `namespacePrefixes` close below it.

         ```json
         {
             "exp": 1730409520,
             "iat": 1730409220,
             "jti": "3cd13f2f-53ba-434e-b1f0-e5375f14bd84",
             "iss": "<http://localhost:8045/realms/edfi>",
             "aud": "account",
             "sub": "61e5e011-4e3c-418c-b974-535bf37bdcc6",
             "typ": "Bearer",
             "azp": "CSClientApp",
             "acr": "1",
             "allowed-origins": [
                 "/*"
             ],
             "realm_access": {
                 "roles": [
                 "offline_access",
                 "default-roles-edfi",
                 "uma_authorization"
                 ]
             },
             "resource_access": {
                 "CSClientApp": {
                 "roles": [
                     "uma_protection"
                 ]
                 },
                 "account": {
                 "roles": [
                     "manage-account",
                     "manage-account-links",
                     "view-profile"
                 ]
                 }
             },
             "scope": "email sis-vendor profile",
             "email_verified": false,
             "clientHost": "172.19.0.1",
             "namespacePrefixes": "uri://ed-fi.org",
             "preferred_username": "service-account-csclientapp",
             "clientAddress": "172.19.0.1",
             "client_id": "CSClientApp"
             }
         ```

         </details>

8. At this point, your DMS client is fully configured with the necessary realm
   roles and claim mappings.

9. To retrieve a client token from Keycloak, follow these steps:
    1. Use the following endpoint:
      <http://localhost:8045/realms/dms/protocol/openid-connect/token>
    2. Provide the required parameters:

        ```js
            Client ID: Your client’s unique identifier.
            Client Secret: The secret generated by Keycloak for your client.
            Grant Type: Use `client_credentials` as the grant type for this request.
        ```

    3. Make a POST request to the above URL with these parameters to receive the
       client token.
    4. Once the request is successful, Keycloak will return a JSON response
       containing the client access token, which you can use to authenticate DMS
       requests to /data endpoints.
    5. To enable authorization to work in DMS, update the
       JwtAuthentication section in appsettings.json file as follows:

        ```js
            "ClientRole": "dms-client",
            "Authority": "http://your-keycloak-url:port/realms/<your-realm>",
            "MetadataAddress": "http://your-keycloak-url:port/realms/<your-realm>/.well-known/openid-configuration",
            "Audience": "account",
            "RequireHttpsMetadata": false, // local http Keycloak only; the application default is true (docs/CONFIGURATION.md)
            "RoleClaimType": "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"
        ```

       `Authority` must equal the realm's `issuer` exactly (`KC_HOSTNAME` +
       `/realms/<your-realm>`), even when DMS fetches metadata over an internal
       hostname; otherwise DMS will not start.

       DMS also requires the metadata document's `jwks_uri` to be on the origin
       (scheme, host and port) of `MetadataAddress`. If DMS fetches metadata over
       an internal hostname, run Keycloak with
       `KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true`. Keycloak's default, `false`, makes
       `jwks_uri` name the public `KC_HOSTNAME`, and DMS will not start.
       Otherwise, point `MetadataAddress` at the public URL.
