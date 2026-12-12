# Testing LanChat with several accounts on one PC

Each test account is a separate profile with its own identity, database, window and ports, so the accounts
behave like separate PCs. Test accounts never touch your real LanChat profile, and they never join the real
"Office" internet-sync workspace. The internet test uses its own workspace, `test-workspace.json`.

Double-click one of these:

| File | What it starts |
|---|---|
| `Test 1 - two accounts on the LAN.cmd` | **Test 1 (LAN)** and **Test 2 (LAN)**: two PCs on the same network, internet sync off |
| `Test 2 - office and home (internet sync).cmd` | **Office PC – LAN only, no internet**, **Office PC – LAN + internet** (the gateway) and **Home PC – internet only** (not on the office LAN) |
| `Reset test accounts.cmd` | closes the test windows, deletes the test profiles and empties the test workspace |

The window title shows which account is which. On first start each account asks for a name; type anything
(e.g. Asha, Meena, Dev). The **X** only hides a window to the tray. To really switch a "PC" off, right-click its
tray icon and choose **Exit**; hover over the tray icons to see which account each one is. Run the same `.cmd`
again to start the accounts you exited (the running ones just come to the front).

The launchers use `dist\LanChat\LanChat.exe` if it exists, otherwise the Debug build or the installed copy.

## Test 1 – LAN

1. In **All users**, each account sees the other with a green dot ("Online").
2. Send messages, a photo, and a file. Try reply, react, edit, **Delete for everyone**, and create a group.
3. Exit **Test 2** (tray › Exit). Send it two messages from Test 1: they show a single ✓ (🕐 if no PC could
   take them yet).
4. Start Test 2 again: the messages arrive, and Test 1 shows ✓✓ and then blue ✓✓ when you open the chat.

## Test 2 – internet sync (office without internet + gateway + home)

Wait about 10–20 seconds after start-up. Then:

1. **All users** on *Office PC – no internet*: the gateway has a green dot ("· internet gateway") and the Home
   PC has a blue dot ("Online via internet"). On *Home PC*, the office PC shows "Online · another office
   network". Status changes (someone starting or exiting) appear within about 15 seconds.
2. **Live:** from *Office – no internet*, message the Home PC. It goes office → gateway (LAN) → Firebase → home.
3. **The ✓☁ tick:** exit *Home PC*. From *Office – no internet*, send Home a message and a small file
   (under 25 MB). The tick goes 🕐 → ✓ (the gateway took it) → **✓☁** (it is now in Firebase).
4. **Nobody has to stay online:** now exit *both office PCs*, then start only *Home PC*
   (`Start-Test.ps1 -Scenario Internet -Account home`). The message and the file arrive from the cloud.
5. **Ticks come back:** start the office PCs again. The sender sees ✓✓, and blue ✓✓ after Home opened the chat.
6. **No internet anywhere:** exit the gateway, then send from *Office – no internet* to Home. It stays at ✓ or 🕐
   (nothing can reach the cloud) and moves on as soon as you start the gateway again.
7. **Big files:** a file over 25 MB to Home waits for a LAN connection; it never goes to the cloud.

## On real PCs

* **Same network:** install on two PCs on the same Wi-Fi/LAN and they find each other automatically.
* **10.163.x (no internet) + 192.168.x (internet):** a PC with only the office network needs at least one PC on
  that same network that also has internet (both networks, or office LAN + mobile hotspot). That PC shows as
  "internet gateway". People at home just need internet.
* If two PCs on different subnets don't see each other, add one IP in **Settings › Network**.

## Command-line options used by the launchers

`--profile <name>` · `--udp <port>` / `--tcp <port>` · `--peer <ip:udpPort>` ·
`--cloud <workspace.json | none>` (which internet-sync workspace to use) ·
`--no-internet` (behave like a PC whose network has no internet) ·
`--label <text>` (window title and tray name) · `--tile <i>/<n>` (place windows side by side)
