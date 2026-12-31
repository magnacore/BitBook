# Devices, backups and recovery

## Add another computer

Each computer gets its own keys, so you **pair** it instead of copying your folder.

1. On the new computer, choose **Add this device to my account**, give it a name and a passphrase. It shows a pairing code.
2. On a computer you already use, open **Me**, **Devices**, and **Scan its code** (or paste the link and choose **Use the pasted code**).
3. Both screens show a **6-digit code**. If they match, confirm on both.

The new computer then fetches your posts and friends from your other devices. You can also add an always-on **node** (a home server that keeps your posts available) or a **storage device** (a rented server or a [friend's box](box.md) that keeps encrypted copies of your posts, which it can't read).

## The primary device

One device is the **primary**: it keeps your audiences up to date. Changes you make on other devices reach friends once the primary is online. To change it, choose **Make primary** next to another device under **Devices**.

## Back up your folder

Under **Me**, **Settings**, in **Backup**, choose **Back up…** and an empty folder, for example on a USB drive. From the command line: `bitbook export <empty folder>`.

A backup holds your posts, settings and contacts, but **no keys**: someone who finds it can read it, but can't post as you. Restore it with your recovery phrase. Keep backups somewhere as safe as your folder itself.

## You lost a device

Open **Me**, **Devices** on another device and choose **Revoke** next to the lost one. It can no longer connect to you or your friends, and posts written afterwards use new keys, so it can't read them.

The app keeps everything the device wrote up to now. If you know it was lost earlier and someone may have used it since, revoke it from the command line with the time you last had it: `bitbook devices revoke <device> --lost-at 2026-11-20T18:00:00Z`. Anything it wrote after that time is then discarded everywhere.

**Some devices don't keep the master key** (if you chose that during setup). On those, BitBook asks for your **recovery phrase** to revoke, add or change devices. It's used for that one action and not kept.

## You lost your devices

Choose **Restore with my recovery phrase** on a new computer and type the 24 words.

- **With a backup:** put the backup where BitBook keeps its folder (`BitBook` in your home folder), or start BitBook with `--folder` and the backup's location, then choose **Restore**: everything comes back as it was. From the command line: `bitbook --folder <backup> init --restore`.
- **Without a backup:** your friends hold copies of your posts. Meet a friend, scan their invite code (**Recover**), and they **approve** your new device. Your posts and friends then come back from their copies, and other friends follow as they approve too.

Then revoke the lost devices (see above).

## If someone else has your recovery phrase

They can become you. Restore your account on a device you trust, revoke every device you don't recognise, and tell your friends not to approve unknown devices for you. Friends see a request under **Friends' new devices** before anyone can use your account with them, so warn them quickly.

## Your keys on another computer

If BitBook finds this computer's keys running somewhere else (for example after copying the folder), it stops and says so. You can **re-key** this device (it gets new keys and you pair it again) and revoke the other copy. Never copy a folder to add a device: pair it.
