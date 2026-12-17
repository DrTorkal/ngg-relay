# ngg-relay

Open-source multiplayer relay for the Normal Golf Game mod. This standalone source builds the same two-player relay for Torkal's public service and independently hosted groups. Release **0.4.1** supports named rooms (NGGR4) and older private code rooms (NGGR3). It contains no game files. A service runs many separate rooms with one host and one guest each.

## Play with a friend

In matching mod builds, choose ordinary Play or load the same course. Open **F2 → Internet**. Leave **Use Torkal's public relay** selected for public play. Create a room, wait for confirmation and copy the entire invite to a friend privately. They paste it and choose **Join Room**. A two-word name alone cannot authorize a guest. If a name is taken, choose another. The old host keeps its reservation.

## Inspect the running service

- [Room admission and forwarding](src/relay/RelayServer.cs) holds an in-memory registry, compares invitation proofs, pairs connections and expires reservations. There is no database, public lobby list, account system, file upload or game-code execution.
- [WebSocket transport and limits](src/relay-web/Program.cs) accepts binary messages at `/relay`. [The homepage](src/relay-web/RelayHome.cs) serves local HTML without scripts or analytics. `GET /healthz` returns service status, supported protocol generations and version. On a public deployment it can also show the exact source revision.
- Compare the commit on the homepage with the deployed commit in Render. The reported version is a transparency aid. It cannot independently attest to the running binary. You can also build the audited files and operate your own service.
- Players connect out to the relay, so friends do not exchange residential IP addresses through the protocol. TLS protects each connection to the hosting provider. The provider and relay operator can observe metadata such as IP addresses, and the relay can inspect forwarded game traffic. There is no end-to-end encryption. Treat every invite as private. The relay sees a label digest and proof for named rooms. A legacy code sends its normalized digest, which is also used to derive its game authentication key. Prefer named rooms.
- Active rooms stay in memory. Application logs omit IPs, headers, payloads, room hashes and invites. They include timestamps, ephemeral trace identifiers, connection roles, phases and error categories. Hosting platforms may keep their own logs. Do not put an invite in a URL.

## Create an independent free relay

These steps work for a person or an AI assistant using the operator's own account. Only the operator needs hosting access. Both players use the same unmodified mod build. Docker and the .NET SDK are optional for local testing.

1. Use your own copy of this repository. Fork it or extract the relay source ZIP into a clean directory and upload only its files to a new Git repository. Include the hidden `.dockerignore`, `Dockerfile`, `render.yaml` and the complete `src` tree. Do not upload an installation, network.json, keys, logs or unrelated project history. A private repository needs its own Render Git provider grant.
2. In [Render](https://dashboard.render.com/), select **New → Web Service**. Choose your repository, or paste the public Git URL and choose its default branch. Select **Docker**, repository root, `./Dockerfile`, Docker context `.`, **Free**, one instance and a region close to your group. Use an available service name, the health path `/healthz` and manual deploys. Keep the Docker startup command. No storage, external database, payment upgrade or personal TLS certificate is required. If Free is unavailable, stop and review the options with the operator.
3. Alternatively, connect your repository using **New → Blueprint** with the provided [render.yaml](render.yaml). Review the proposal for one free Ohio service before applying. Use either this path or step 2. Deploy just one instance per address. The room registry lives inside the process.
4. Wait for a **live** deploy. Copy the hostname Render actually assigns. Open `https://YOUR-HOST.onrender.com/healthz`. Expect `status` equal to `ok`, `version` equal to `0.4.1` and `protocol` equal to `NGGR4`. Leave `NGG_PUBLIC_REPO` unset for private operation. The independent server makes no callback to Torkal.
5. Save the following as UTF-8 **network.json** beside **NGG Mod Manager.exe**, one directory above Game, on both PCs. A flat legacy installation reads it beside the game executable. Replace the example hostname with your own. Keep the `wss` scheme and `/relay` path. Only the address belongs in this file.

```json
{"relayEndpoint":"wss://YOUR-HOST.onrender.com/relay"}
```

6. Disconnect, choose **F2 → Internet → Use private relay** and press **Load network.json** on both PCs. Create a room and join with the full confirmed invite. Verify both players see one another move and take shots. For a co-op check, import identical copies of the course and try a shared bounty. A green health check verifies HTTP only.
7. To update, test a new commit locally, record the known-good commit and choose **Manual Deploy** for your service. Let both players finish first. Changing deployments loses active rooms. Verify the revision, health and a two-player connection. To roll back, redeploy the previous working revision or use a retained [Render rollback](https://render.com/docs/rollbacks). Recreate the room. Keep both player builds matched.

An operator who wants source links on a public fork can explicitly set `NGG_PUBLIC_REPO` to the public GitHub owner and repository, for example `example/relay`. The service combines this with Render's `RENDER_GIT_COMMIT`. Keep the setting empty if your repository is private.

## Troubleshooting and operating costs

- With matching client 0.3.173 or newer, F2 shows the time left between attempts. After a mistake, correct the invite immediately. Repeated unsuccessful attempts in a 30-second window introduce waits of 1, 2, 4 and then 5 seconds. While waiting you can still edit the invite. The client clearly distinguishes a manual retry from automatic recovery.
- The server independently checks repeated refusals by observed socket address, room identifier and host or guest role. It tracks abandoned host reservations under ten seconds across different room names for that address. Neither a blocked click nor an active pairing extends the wait. Pairing clears the applicable history, which also resets after 30 seconds without a counted attempt. The server bounds recent records in memory and never sends its internal address tag to a player.

- A sleeping free service can take about a minute to wake. Wait through the connection progress, or disconnect to cancel. A wrong invite, full room, incompatible course, or a name collision does not mean an outage.
- On an older private server such as 0.3.2, both players select **Legacy relay** under the private option and enter the same strong shared phrase. One chooses **Create Room** and the other **Join Room**. A legacy rejection can mean several things. Check the address, the server generation and the active reservation. After upgrading the server, turn off legacy mode on both PCs and create a fresh invite.
- Set limits below as needed. Many players behind one network or a reverse proxy may share a remote address. The server uses the socket peer and ignores untrusted forwarded headers. Monitor rejection counts before adjusting caps. Test expected demand locally. Configuration ceilings do not guarantee hardware capacity.
- Watch **Billing → Monthly Included Usage** and the service's **Metrics → Outbound Bandwidth**. Free services share workspace hours and bandwidth. Usage with a linked payment method can incur bandwidth overages. The pipeline spending limit covers builds. Connection and traffic limits reduce exposure but are not a monthly billing cap. If demand is unexpected, suspend this service in its dashboard and investigate before resuming. Do not send background requests to prevent sleep.
- Consult current [free service behavior](https://render.com/docs/free), [outbound pricing](https://render.com/docs/outbound-bandwidth), [WebSockets](https://render.com/docs/websocket) and [Render environment variables](https://render.com/docs/environment-variables).

## Protocol and defaults

The WebSocket subprotocol stays `ngg-relay-v3` for framing compatibility. Browser-origin upgrades, query strings and text frames are rejected. Clients send NGGR3 or NGGR4 followed by H or J and a 32-character ASCII hex identifier. Named rooms add a separate 32-character hex proof derived from the full normalized invite. The two generations use separate namespaces. The v3 health probe uses P and 32 zeroes. After pairing, the service forwards the binary stream. A game version mismatch is handled by the players' handshake.

Responses are single bytes. 0 confirms host registration, 1 confirms pairing, 2 is an ambiguous legacy refusal, 3 confirms a legacy probe, 4 means name taken, 5 means room capacity, 6 means unavailable or incorrect invite, 7 means full, 8 means expired, 9 means invalid request and 10 means the same reservation already exists. Registration cannot evict a host. A joining player with an incorrect proof receives no confirmation that a room exists.

NGGR4 responses 11 through 15 mean that the next attempt must wait 1 through 5 seconds, respectively. Older clients can show a generic version warning for these responses. Update both PCs for countdowns. NGGR3 keeps its ambiguous refusal. Existing capacity and request limits apply separately, and a hosting provider can request a longer wait with an HTTP Retry-After header.

| Environment variable | Default | Meaning |
| --- | ---: | --- |
| NGG_MAX_ROOMS | 64 | Waiting and paired rooms together |
| NGG_MAX_CLIENTS | 128 | Active clients on one service |
| NGG_PER_IP_CLIENTS | 32 | Active sockets per observed address, bounded by the total |
| NGG_ATTEMPTS_PER_MINUTE | 120 | Attempts per observed address |
| NGG_RATE_BYTES_PER_SECOND | 65536 | Per forwarding direction, per one-second window |
| NGG_PAIR_TIMEOUT_MS | 600000 | Unpaired host lifetime |
| NGG_HANDSHAKE_TIMEOUT_MS | 10000 | Time to deliver the application request |
| NGG_IDLE_TIMEOUT_MS | 15000 | Paired read timeout |

## Reproduce a local build

Use .NET 10, with Node 22 or later for the optional loopback test. Run from the repository root. There are no external NuGet packages. The test runs its own disposable process on localhost, creates synthetic rooms and exits. Do not expose an unencrypted loopback test port to the internet.

```sh
dotnet publish src/relay-web/NggRelayWeb.csproj -c Release -o out --configfile src/relay/NuGet.Config
dotnet out/NggRelayWeb.dll --version
node tests/check.mjs out/NggRelayWeb.dll
```

The [Dockerfile](Dockerfile) builds from Microsoft's .NET 10 images and runs as an unprivileged user. Upstream image tags receive servicing updates, so binaries may differ between builds. SHA256SUMS.txt lists the exact source files for this release. Regenerate the manifest when changing files in a fork.
