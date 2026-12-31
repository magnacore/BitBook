# Getting started

## What you need

- A computer running Linux or Windows (64-bit Intel or AMD), or a Mac with Apple Silicon (M1 or later).
- Ideally, a **relay address** from a friend who runs one, or your own (see [Relays](relays.md)). BitBook asks for it during setup, because there's no BitBook company relay to fall back on. You can also add it later.
- Ten minutes, a pen and paper.

## Set up

When BitBook starts on a computer for the first time, it offers three paths:

- **I'm new to BitBook**: makes a new account. Use this the very first time.
- **Add this device to my account**: you already use BitBook on another computer. See [Devices](backups-and-recovery.md#add-another-computer).
- **Restore with my recovery phrase**: you lost your devices. See [Recovery](backups-and-recovery.md#you-lost-your-devices).

For a new account:

1. **Your name, as friends see it**, and a name for this computer (for example "Laptop").
2. **A passphrase for this device**, twice. It protects your keys on this computer, and you type it when BitBook starts. Choose one you'll remember: it can't be recovered, though your recovery phrase can always set up the computer again.
3. **Turn on disk encryption.** The passphrase protects your keys, but your posts and photos are stored as ordinary files. Turn on your computer's disk encryption (LUKS on Linux, BitLocker on Windows, FileVault on macOS), so a lost or stolen computer doesn't give them away.
4. **Your recovery phrase**, shown once. Write the 24 words on paper, in order, and keep the paper somewhere safe. BitBook then asks for three of them to check. Don't photograph it or keep it in a file: anyone with these words can become you, and without them a lost account can't come back unless a friend helps.
5. **Relay address**: paste the `https://…` address your friend gave you, or choose **Not now** and add one later under **Settings**, **Network**, **Relays**. Until then, BitBook shows **No relay**: friends on strict networks may not reach you.
6. **Are you at home?** If you're on your own home network, say yes: your devices and friends who visit find each other directly. Say "Not now" on a café or office network.
7. **Show my code now**: if a friend is with you, show them your invite code. Otherwise, choose **Done**.

## Your photo

Open **Me** and choose **Add a photo**. BitBook keeps a small copy of the picture, without the location your camera may have stored in it, and your friends see it beside your posts after the next sync. **Change photo** and **Remove photo** are in the same place. Your own picture file isn't touched. (BitBook uses FFmpeg to prepare the photo; Linux systems usually have it.)

## Your first post

Open **Timeline** and write a post. It goes to **Friends (everyone)** unless you choose an audience. Friends receive it the next time their BitBook reaches yours, or a mutual friend's.

Until you have friends, nobody receives anything. That's how BitBook works: you only ever share with people you've met. See [Friends](friends.md).

## Start with your computer

BitBook's background service keeps sharing after you close the window, until you turn the computer off. To have it start again by itself, open **Me**, **Settings**, and turn on **Start when I sign in to this computer**. It then waits for your passphrase as usual; if you set **Unlock · Mode** to "keyring" as well, it unlocks by itself with the password store of your system, and posts come and go before you open the app.

## The command line

Everything in the app is also available in a terminal, through the `bitbook` command, for example:

```bash
bitbook init                 # create your account (or --join, or --restore)
bitbook invite               # show an invite for a friend who's with you
bitbook post "Hello!"        # post to your friends
bitbook timeline             # the newest posts
bitbook --help               # every command
```

## Where your folder is

Your folder is `BitBook` in your home folder, unless you start BitBook with `--folder` and another location. It holds everything: open it with a file manager and you'll find your posts as readable files. **Don't copy it to another computer to add a device**: each device needs its own keys, so use **Add this device** instead. To keep a copy safe, use **Back up** (see [Backups](backups-and-recovery.md#back-up-your-folder)).
