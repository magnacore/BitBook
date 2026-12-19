# Security policy

BitBook is a private, friend-to-friend social network: your keys, your posts and your friends' posts live on your own devices, and the people you trust depend on it working as promised. We take reports of security problems seriously and are grateful for them.

## Reporting a vulnerability

**Please don't open a public issue for a security problem.**

Report it privately through GitHub's **private vulnerability reporting**: on the repository's **Security** tab, choose **Report a vulnerability**. Only the maintainers see the report, and we can discuss it, prepare a fix and publish an advisory there with you.

The repository is [github.com/magnacore/BitBook](https://github.com/magnacore/BitBook); the form is at [github.com/magnacore/BitBook/security/advisories/new](https://github.com/magnacore/BitBook/security/advisories/new).

A useful report says:

- what's affected: the version or commit, the operating system, and which part (daemon, networking sidecar, GUI, CLI, plugin host, protocol)
- what an attacker can do, and what they need first (for example "a friend", "anyone who knows my endpoint ID", "a plugin with the posts permission")
- the steps to reproduce it, or a proof of concept
- whether you've seen it used against anyone

Never send real keys, recovery phrases, passphrases or someone's folder. Test data you made yourself is enough.

## What happens next

1. We confirm we've received the report and ask anything that's unclear.
2. We check it against the [threat model](THREAT_MODEL.md) and work out how serious it is.
3. We fix it, with a test that shows the problem and its fix, and change the [spec](SPEC.md) and the threat model if they were wrong.
4. We agree a publication date with you, release the fix, and publish an advisory. We credit you by the name you choose, or not at all if you prefer.

Please give us the chance to release a fix before you publish anything.

## Supported versions

BitBook hasn't had a release yet. Once it has, security fixes go into the latest release (urgent ones as a `hotfix/X.Y.Z` release) and into the development branch.

## Scope

**In scope:** anything that breaks a promise in the [threat model](THREAT_MODEL.md) (§1), for example:

- someone who isn't an approved friend reading your content, connecting to you, or learning your IP address
- forging or altering a post, chat, comment, device list or any signed document in someone's name
- a friend getting more than the audience you chose, or a removed friend or revoked device still reading new posts
- a storage device (role `storage`) reading anything but ciphertext
- a plugin getting past its permissions, its sandbox (where there is one), its keys-free design, or the folder it may not write
- another local user or process using your daemon
- anything that contacts a central service or sends data off the machine outside the protocol (BitBook has no telemetry)
- crashes or resource exhaustion that a stranger or a friend can trigger remotely
- cryptographic mistakes in the protocol or its implementation

**Out of scope**, as the threat model explains (§4):

- malware already running with your user account's privileges (A12)
- traffic analysis by a network observer: IP addresses, timing and volume (A4)
- what a friend does with posts they were allowed to see (A7)
- the folder being readable on a lost device without full-disk encryption (A9: BitBook recommends turning it on)
- plugins on macOS, which run unsandboxed by design, with a warning (A10)
- a user approving a friend or device without comparing the confirmation codes (A2, A3, A16)
- relays run by friends seeing endpoint IDs and timing (A6)

If you're unsure whether something counts, report it anyway.

## Testing safely

Test only on installations and accounts you own. Don't access, change or delete other people's data, and don't attack friends' devices or relays you don't run. Good-faith research within these limits is welcome.
