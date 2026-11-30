# Middleware: sign-in and all app traffic through the token function

Status: design, 30 Nov 2026. Not built. Decisions from the user on 30 Nov are marked **(decided)**.

## Why

Workers sign in against the middleware rather than D365FO. The app talks only to the middleware, which forwards everything to D365FO.

## Decisions (30 Nov 2026)
1. The middleware does sign-in **and carries all app traffic** to D365FO **(decided)**.
2. It is the existing **token function** (`azure-token-function/TokenFunction`), extended **(decided)**. It already runs in the customer's Azure, has a storage account, and checks device-key signatures.
3. **D365FO pushes** changed users to the middleware **(decided)**.
4. **D365FO stays the master for PINs.** A PIN change goes to D365FO as today; the middleware updates its copy at once and the next sync confirms it **(decided)**.

Licensing doesn't change: the licences follow the workers and devices whose data reaches D365FO, whichever way it travels.

## How it fits together

```
handheld --(device-key signed)--> middleware /api/signin       checks the PIN against its users table
handheld --(session token)------> middleware /api/d365/{path}   forwards to D365FO with the middleware's own token
D365FO batch ---(push key)------> middleware /api/sync/users    changed users, devices and licence state
```

### 1. Users in the middleware
- A new table, `HsmoUsers`, in the Function App's storage. PartitionKey is the company. RowKey is the lower-case user name.
- Columns, copied from D365FO:
  - from `HSMobileOpsUser`: `PasswordHash`, `PasswordSalt`, `HashIterations`, Active, MustChangePassword, cycle count supervisor, external counter, display name, employee;
  - from `HSMobileOpsUserWarehouse`: warehouses, with the default one marked;
  - from `HSMobileOpsUserModulePermission`: menu access;
  - the last modified time.
- PINs are checked the same way as `HSMobileOpsPassword::hash` and `verify`: PBKDF2, the same salt, iteration count and hash length, and a constant-time compare. The PIN itself is never stored or logged.
- Lockout lives in the middleware, using the same limits as D365FO. Failed attempts are reported to D365FO with the sign-in log.
- Devices and licence state are pushed too: active device, licence expiry and device limit. The middleware can then refuse with the same codes as today without asking D365FO: `NO_LICENSE`, `LICENSE_EXPIRED`, `DEVICE_LIMIT_REACHED`, `DEVICE_INACTIVE`.

### 2. Sync: D365FO pushes
- A new batch job, `HSMobileOpsMiddlewareSyncBatch`, runs every 5 minutes. It sends the users, warehouse rows, menu rows and devices changed since the last run that succeeded.
- A full resend can be started by hand from the parameters. It is also needed the first time.
- It posts JSON to `/api/sync/users`, in batches of 500.
- The middleware upserts the rows. A user removed or deactivated in D365FO arrives as inactive.
- **How D365FO proves it is D365FO:** a push key, i.e. the function key of the sync endpoint.
  - It is stored encrypted in a write-only field on the HSMobileOps parameters, with its own privilege, in the same way as the FCM key design.
  - The user pastes it. It is never handled for them.
- A deactivation or PIN reset in D365FO takes effect within about 5 minutes. A save on the Hub users form also pushes that user at once, so it doesn't wait for the batch.

### 3. Sign-in: `/api/signin`
- The request is signed with the device key, using the same protocol as `/api/token`: `HSMODEV1-SIGNIN\n{deviceId}\n{userName}\n{timestamp}\n{nonce}`. The PIN goes in the body over TLS.
- The answer has the same shape as D365FO's `SignInServiceResponse`: the session, warehouses, menu access and flags.
- It adds a **session token**:
  - a short-lived signed token for this worker on this device;
  - valid for 12 hours, and renewed while the app is in use;
  - signed with a key held in Key Vault and reached by the Function App's identity.
- The sign-in log and device last-seen are queued and written to D365FO in the background, through the existing endpoints.
- A PIN change goes to D365FO through `/api/d365`, and the middleware updates its own row once D365FO accepts it.

### 4. Gateway: `/api/d365/{*path}`
- Every REST call the app makes today goes here instead: `/api/services/HSMobileOps...` and the OData `/data/...` entities the app uses.
- The middleware checks:
  - the session token;
  - that the device is still active;
  - that the path is on an allow-list (HSMobileOps services and the app's entities only).
- It then forwards to D365FO:
  - with its own D365FO token, from the app registration through its managed identity (`tools/d365-app-token/D365AppToken.cs`);
  - with headers `X-HSMO-User` and `X-HSMO-Device` added, so D365FO can log and later enforce who made the call.
- Body, status and headers pass through unchanged. D365FO error codes reach the app as they are today.
- File uploads to blob storage SAS URLs returned by D365FO (DMF packages) stay direct; they don't pass through the middleware.
- **Timeouts:** the Function App must run on a plan without the 230-second HTTP limit (Flex Consumption or Premium), because a posting call can run long.

### 5. The app
- It routes through the middleware only when the device was set up with a device setup code, which names the token service, **and** the middleware's `/api/config` says the gateway is on.
- Otherwise it calls D365FO directly as today. Older app versions keep working unchanged (no forced updates).
- Offline sign-in on the handheld is unchanged.
- The device's own D365FO token isn't needed in gateway mode: only the middleware holds a D365FO token.

## Phases (pause for review after each)
1. **Sync.** Users table, `/api/sync/users`, the D365FO push batch, the parameters field and the full resend. Test on the dev VM by pushing AAC's users and comparing counts and hashes.
2. **Sign-in.** `/api/signin`, session tokens and the background sign-in log. The app signs in through the middleware when gateway mode is on. Test: sign in, wrong PIN, lockout, deactivated user, inactive device.
3. **Gateway.** `/api/d365/{*path}` with the allow-list, and the app routing every call through it. Test a full count end to end, a PO receipt, and a long posting.

## Open questions
- **Session length:** is 12 hours right for shifts?
- **D365FO enforcing `X-HSMO-User`** against the user in each request body. Recommended later, not in phase 3.
- **Where the middleware is hosted for customers who set up devices with a connection QR (client secret)** rather than device setup codes. Those devices stay direct unless they move to setup codes.

## Rules
- Every new X++ object uses the `HSMobileOps` prefix.
- Deploy to the dev VM only, hash-checked.
- Never handle the push key or other secrets: the user pastes them.
- New endpoints only. Existing REST endpoints don't change.
- No customer data in logs or screenshots.
