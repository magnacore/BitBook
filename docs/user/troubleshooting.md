# Troubleshooting

## A friend's posts don't arrive

- **Is either of you online?** Posts travel between running devices. If your friend's computers are all off, their posts arrive when one is back, or through a mutual friend, or through their [box](box.md) if they have one.
- **Sync now:** choose **Sync now** under **Sync status** (or run `bitbook sync`). **Last synced** next to each friend shows when you last heard from them.
- **Is a relay set?** Without one, friends behind strict networks can't reach you (the app shows **No relay**). See [Relays](relays.md).
- **Was the audience right?** A post to an audience only reaches its members.
- **Sync warnings:** BitBook sets aside anything that doesn't check out (a forged or damaged file) and pauses a friend who sends far too much. **Sync status** lists these (or `bitbook sync warnings`). It's rarely your friend's fault; their next good update usually clears it.

## A photo or video doesn't download

Large files download on their own only up to a limit (50 MB by default; 500 MB for close friends). Tap the file to download it anyway, or change the limits in **Settings** (`media.auto_download_mb`). `bitbook sync transfers` shows downloads in progress.

## A file only shows its folder, and doesn't open

BitBook opens pictures, videos, music and documents. Anything that could be a program (`.exe`, scripts, unknown types) is only shown in its folder, because running a program is the easiest way to harm your computer. If a friend sent one, ask them about it first, on a call or in person; then you can start it from there yourself. Windows and macOS may warn you as well.

## "Disk nearly full"

BitBook always leaves 1 GB free and stops downloading before that. In **Me**, **Settings**, lower **Retention · Months** (how many months of friends' posts are kept, 6 by default) or the disk cap under **Storage**, or free some space. Over the cap, the oldest photos and videos of the friend whose files take the most space go first. Your own posts are never removed automatically.

## BitBook won't unlock

- Check the passphrase: it's per device, and can't be recovered.
- If it's lost, set the computer up again with your recovery phrase (**Restore with my recovery phrase**) and revoke the old entry from another device.

## "This device's keys are in use on another machine"

The folder was copied, or a disk image restored, and the same keys run twice. BitBook stops to keep your account safe. If you moved the folder, say so. If you copied it, **re-key** this device and pair it again, then revoke the other copy. See [Devices](backups-and-recovery.md#your-keys-on-another-computer).

## "Your device lists disagree"

Two of your devices changed your device list at the same time. Choose **Merge device lists** under **Devices** to combine them.

## A friend restored their account

You'll see their new device under **Friends' new devices**. Ask them before approving: see [Friends](friends.md#when-a-friend-gets-a-new-device).

## I edited or deleted a file in my folder by hand

BitBook notices. A post you edit by hand becomes an edit (friends see the new text, and the signed original is put back); a post file you delete becomes a delete. A file it can't use is moved to `.local/quarantine/` in your folder, and removed files (deleted posts, removed attachments) go to `.local/trash/`. The trash is emptied of anything older than 6 months, so deleted videos don't fill your disk for ever; change that with `storage.trash_months` in `bitbook.toml` (0 empties it at once). The quarantine is kept until you empty it.

## Reporting a bug

Open an issue at [github.com/magnacore/BitBook/issues](https://github.com/magnacore/BitBook/issues) with what you did, what you expected and what happened. Leave out your recovery phrase, passphrase and personal posts. Security problems go to [SECURITY.md](../../SECURITY.md) instead, privately.
