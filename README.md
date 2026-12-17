# SharedBanlist Plugin for IW4MAdmin

Share bans and unbans between IW4MAdmin servers.

---

## 🔑 API Key Access

To use the shared banlist API, you will need an API key.  
Please contact **draakoor** via **Discord** to request one.  
Frontend: https://hsngaming.de/api/bans.php
<img width="1907" alt="image" src="https://github.com/user-attachments/assets/008acc38-9daf-4a44-bc89-a15e14680b20" />

---

## 📦 Installation

1. **Download the Plugin**  
   Go to the [Releases](https://github.com/draakoor/sharedbanlist/releases) section and download the latest `.dll` file.

2. **Install the Plugin**  
   Place the `.dll` in the `Plugins` folder of your IW4MAdmin installation.

3. **Configure the plugin**

   Create or edit `Configuration/sharedbanlist.json`. If you are upgrading from 2.0, keep your existing configuration.

   ```json
   {
     "ApiEndpoint": "https://hsngaming.de/api/api.php",
     "ApiKey": "yourapikey",
     "BanMethod": "kick"
   }
   ```

4. **Restart IW4MAdmin**

   Check the console after one minute. The plugin reports the number of unique bans and skipped entries on the first successful sync and when the counts change.

## Ban checks

The plugin checks connecting players and repeats the check for online players every minute. It accepts both `player_id` from the PHP API and `PlayerId` or `playerId` from other deployments. IDs can be decimal strings or JSON integers. Rows without a valid, nonzero 64-bit ID are skipped.

- `kick` uses IW4MAdmin's game-specific kick command. Use this mode for HMW-Mod and H1-Mod.
- `banclient` targets the matching player's current slot.
- `ipban` also checks the player's IP address. If only the ID matches, the plugin kicks the player to avoid banning an unrelated address.

## Build and test

Run `dotnet test SharedBanlist.sln -c Release` with the .NET 8 SDK or later. The plugin DLL is written to `bin/Release/net8.0/SharedBanlist.dll`. The tests use simulated servers and HTTP responses.
