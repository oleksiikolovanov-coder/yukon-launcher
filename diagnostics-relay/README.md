# YukonRP diagnostics relay

This Cloudflare Worker keeps the Telegram bot token out of the distributed launcher and client.
The launcher sends bounded diagnostic JSON to the Worker; the Worker chooses the `launcher` or
`client` forum topic and forwards plain text plus small log attachments.

## Deploy

1. Copy `wrangler.toml.example` to `wrangler.toml` and fill the chat/topic IDs.
2. Run `npx wrangler login` and `npx wrangler deploy` from this directory.
3. Add secrets interactively (they must never be committed):

   ```powershell
   npx wrangler secret put TELEGRAM_BOT_TOKEN
   npx wrangler secret put INGEST_KEY
   ```

4. Put the resulting Worker URL in `servers.json` as `diagnosticEndpoint` and the same random
   ingest key as `diagnosticApiKey`. The ingest key only authorizes reports and can be rotated;
   it is not the Telegram token and cannot control the bot.

Use a random ingest key of at least 32 bytes. For example:

```powershell
$bytes = New-Object byte[] 32
[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
[Convert]::ToBase64String($bytes)
```

The supplied Telegram token has been shared in chat and must be rotated with BotFather after the
initial topic-ID tests. Store the replacement only as the Worker secret.
