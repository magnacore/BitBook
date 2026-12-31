# Changelog

What's new in each release of BitBook, for the people who use it. Versions follow [Semantic Versioning](https://semver.org/). Test builds (`testN`) aren't listed: they lead up to the next release.

## 1.0.0 (not released yet)

The first release: a private social network between people who have met, with no company and no server in the middle.

### What you can do

- **Make an account** in a few minutes, without an email address or phone number. If you lose your devices, your recovery phrase (24 words on paper) brings the account back, and your posts return from a backup or from a friend's copy.
- **Add friends face to face** by scanning a code, or on a call by comparing six digits.
- **Post** text, photos and videos to all your friends or to a smaller audience you choose. Edit and delete your posts, comment, and react.
- **Chat** with a friend, with attachments.
- **Watch and listen** inside the app: photos open in a viewer, videos and music play where they're posted, and nothing plays until you ask.
- **Use several computers** at once with the same account. Pair a new one with a code.
- **Keep your posts available** while your computers are off: friends pass them on to each other, and an always-on device of yours, or a storage device that holds only encrypted copies, can help.
- **Add plugins** written by others. Each gets only the permissions you tick.
- **Use the command line**: `bitbook` sets up accounts, posts, chats, and manages friends and devices from a terminal.

### Your data

- Everything is in one folder on your computer: posts as plain Markdown files, photos and videos as ordinary files. You can read it without BitBook, and back it up by copying it.
- Friends' older posts are removed after 6 months unless you choose otherwise.

### What to know before you start

- **BitBook runs on** Linux and Windows (64-bit Intel or AMD), and on a Mac with Apple Silicon. There's no phone app yet.
- **On strict networks you need a relay** that you or a friend runs. BitBook has none of its own. Many home routers work without one.
- **Friends must be online now and then.** A post reaches a friend when one of your devices, or a mutual friend's, is on at the same time as theirs.
- **Plugins aren't sandboxed on a Mac**, nor on Linux without bubblewrap. BitBook warns you before you install one.
- **Turn on your computer's disk encryption.** Your passphrase protects your keys, but your posts and photos are ordinary files.
- [What BitBook protects, and what it can't](docs/user/privacy.md) says the rest.
