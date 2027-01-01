# What BitBook protects, and what it can't

BitBook is built so that your social life stays between you and the people you've met. Here's what that means in practice, and where its protection ends. The full technical version is the [threat model](../../THREAT_MODEL.md).

## What BitBook promises

- **Only people you approved can read your posts:** the friends in the audience you chose, and your own devices. Nobody else can even connect to your computer.
- **Nobody can fake a post in your name**, or change one. Every post is signed by the device that wrote it, and everyone checks the signature.
- **No company sees anything.** There's no central server, no account with anyone, no ads and no telemetry. Your IP address is shared only with friends.
- **Your data stays yours**, in a folder on your devices. You can read it, back it up and delete it.

## What it can't do

- **It can't take back what a friend has seen.** Unfriending stops new posts, but a friend keeps what they already received, and could copy or share it. Share with people you trust.
- **It doesn't hide who you talk to from your internet provider.** Traffic is encrypted, but someone watching your network sees that your computer talks to certain addresses, when, and how much. BitBook isn't an anonymity tool.
- **It can't protect a computer that's already compromised.** Malware running on your account can read what you can read.
- **Your folder is readable on your disk.** The passphrase protects your keys, not your posts and photos. Turn on disk encryption so a lost or stolen computer doesn't give them away.
- **A relay sees who talks to whom.** It can't read anything, but it sees which devices connect, and when. Use a relay run by you or a friend.
- **Approvals are only as good as the codes you compare.** When adding a friend or a device, always check that the 6-digit codes match. And approve a friend's "new device" only after asking them: someone with their recovery phrase would look the same.

## Plugins

Plugins add features to BitBook. Each runs as a separate program with only the permissions you grant, and never gets your keys. On Linux and Windows, plugins are sandboxed: no network, no access to your files. On macOS they aren't, and BitBook warns you before you install one: install plugins only from people you trust. If an update isn't signed by the person who signed the version you have, BitBook says so and asks again: install it only if you know why. A plugin's notifications always start with its name.

## Storage devices

A storage device (a rented server, or a friend's always-on [box](box.md)) keeps copies of your posts so friends receive them while your computers are off. It only ever holds encrypted copies it can't read, and never your private messages. It does see how much you post and when, and it can delete its copies; friends then wait for your own devices. When you delete a post, its copies leave the storage device too, once it hears from your [primary device](backups-and-recovery.md#the-primary-device).
