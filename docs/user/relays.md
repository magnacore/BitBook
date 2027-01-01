# Relays for friend circles

## Why you need one

BitBook connects your computer straight to your friends' computers. Home routers and office networks often stop two computers from reaching each other directly. A **relay** is a small server, reachable from the internet, that both sides connect to, so traffic can pass between them.

The relay **can't read anything**: everything between friends is encrypted end to end, and the relay only forwards it. It does see which devices talk to each other, and when. That's why BitBook has no company relay: the relay should belong to you or to someone in your circle.

## One relay per friend circle

A friend circle usually shares one relay. One person with a little technical confidence runs it, and everyone else enters its address during setup (or later under **Settings**, **Network**, **Relays**). Your relay address syncs to your other devices, and friends learn which relay to use for you from your devices automatically.

You can list more than one relay. Up to 16 addresses are allowed, each starting with `https://`.

## Running a relay

A relay needs a computer that's always on and reachable from the internet, with a domain name and a certificate: a small rented server, or a Raspberry Pi at home with port forwarding.

BitBook comes with a **relay recipe**: [deploy/relay/](../../deploy/relay/README.md), with Docker Compose or a service for a Raspberry Pi or rented server, and an automatic certificate from Let's Encrypt. You need a domain name pointing at the machine and three ports open. The recipe hasn't been tried on a real server yet, so expect rough edges and tell the maintainers what went wrong.

## Without a relay

Friends on the same home network, and friends whose networks allow direct connections, still reach each other. The app warns you with **No relay** when none is set, because friends behind strict networks may not reach you at all.

Friends also help each other through home routers, without a relay:

- When your computer talks to a friend's, the friend's tells it the address the internet sees it at. Your computer shares that address with your friends only, so they can reach you.
- When two friends can't reach each other, a **mutual friend** whose computer both can reach introduces them: it tells each where the other is, and both computers try at the same moment, which most home routers let through. A computer that's always on in your circle (a friend's home server, for example) makes this work best.
- **Everyone was offline for a while?** Your computer keeps listening at the same place, so your friends look for you where you were. If your internet provider gave you another address meanwhile, a friend who is online and knows both of you, or a relay, brings you together again.

This works with most home routers. Some mobile and office networks change their address for every computer they talk to; behind those, only a relay helps.

## Privacy settings that go with it

- **Local discovery** (`network.mdns`): on networks you marked as trusted, your devices announce themselves so nearby devices find them. On other networks, they only listen.
- **Distributed lookup** (`network.dht`): friends find your current relay through a public lookup network. Only your device's ID and its relay's address are published there, never your IP address. You can turn publishing off (`network.dht_publish`) or the lookup off entirely; friends then rely on the addresses your devices last sent them.
