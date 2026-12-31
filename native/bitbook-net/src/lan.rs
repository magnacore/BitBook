// SPDX-License-Identifier: GPL-3.0-or-later
//! The local network's fingerprint, for the mDNS `trusted` mode (SPEC §10.1, TODO D8):
//! `hex(first 16 bytes of BLAKE3.derive_key("bitbook/v1/lan-fingerprint", gateway_mac))`.
//!
//! The gateway is the next hop of the IPv4 default route, and its MAC comes from the neighbour table: read from
//! `/proc` on Linux, and through `netdev`, which iroh uses for the same, on macOS and Windows. When either is
//! unknown (no default route, some VPNs), there's no fingerprint, and the network counts as untrusted: mDNS then
//! doesn't announce (fail closed).

use std::fmt::Write;
use std::net::Ipv4Addr;

/// The `derive_key` context of network fingerprints (SPEC §2.3).
pub const LAN_FINGERPRINT_CONTEXT: &str = "bitbook/v1/lan-fingerprint";

/// The fingerprint of a network whose default gateway has this MAC address.
#[must_use]
pub fn fingerprint(gateway_mac: [u8; 6]) -> String {
    let key = blake3::derive_key(LAN_FINGERPRINT_CONTEXT, &gateway_mac);
    key[..16].iter().fold(String::with_capacity(32), |mut hex, byte| {
        let _ = write!(hex, "{byte:02x}");
        hex
    })
}

/// The current network's fingerprint, or `None` when it can't be determined.
#[must_use]
pub fn current() -> Option<String> {
    current_gateway_mac().map(fingerprint)
}

#[cfg(target_os = "linux")]
fn current_gateway_mac() -> Option<[u8; 6]> {
    let route = std::fs::read_to_string("/proc/net/route").ok()?;
    let (interface, gateway) = default_gateway(&route)?;
    let arp = std::fs::read_to_string("/proc/net/arp").ok()?;
    gateway_mac(&arp, &interface, gateway)
}

#[cfg(any(target_os = "macos", target_os = "windows"))]
fn current_gateway_mac() -> Option<[u8; 6]> {
    let gateway = netdev::get_default_gateway().ok()?;
    known_gateway(&gateway.ipv4, gateway.mac_addr.octets())
}

#[cfg(not(any(target_os = "linux", target_os = "macos", target_os = "windows")))]
fn current_gateway_mac() -> Option<[u8; 6]> {
    None
}

/// The MAC of an IPv4 gateway, when it's known: `netdev` gives zeros while the neighbour table has no entry for it.
#[must_use]
pub fn known_gateway(ipv4: &[Ipv4Addr], mac: [u8; 6]) -> Option<[u8; 6]> {
    (!ipv4.is_empty() && mac != [0; 6]).then_some(mac)
}

/// Finds the IPv4 default route with the lowest metric in `/proc/net/route` text: its interface and gateway.
#[must_use]
pub fn default_gateway(route_table: &str) -> Option<(String, Ipv4Addr)> {
    const RTF_UP: u32 = 0x1;
    const RTF_GATEWAY: u32 = 0x2;
    route_table
        .lines()
        .skip(1)
        .filter_map(|line| {
            let fields: Vec<&str> = line.split_whitespace().collect();
            let (interface, destination, gateway, flags, metric, mask) = (
                fields.first()?,
                fields.get(1)?,
                fields.get(2)?,
                fields.get(3)?,
                fields.get(6)?,
                fields.get(7)?,
            );
            let flags = u32::from_str_radix(flags, 16).ok()?;
            let is_default = *destination == "00000000" && *mask == "00000000";
            if !is_default || flags & (RTF_UP | RTF_GATEWAY) != RTF_UP | RTF_GATEWAY {
                return None;
            }
            // The kernel prints the address in host (little-endian) byte order.
            let gateway = Ipv4Addr::from(u32::from_str_radix(gateway, 16).ok()?.swap_bytes());
            Some((metric.parse::<u32>().ok()?, (*interface).to_owned(), gateway))
        })
        .min_by_key(|(metric, _, _)| *metric)
        .map(|(_, interface, gateway)| (interface, gateway))
}

/// Finds the complete neighbour entry for `ip` on `interface` in `/proc/net/arp` text.
#[must_use]
pub fn gateway_mac(arp_table: &str, interface: &str, ip: Ipv4Addr) -> Option<[u8; 6]> {
    const ATF_COM: u32 = 0x2;
    arp_table.lines().skip(1).find_map(|line| {
        let fields: Vec<&str> = line.split_whitespace().collect();
        let (address, flags, mac, device) = (fields.first()?, fields.get(2)?, fields.get(3)?, fields.get(5)?);
        let complete = u32::from_str_radix(flags.trim_start_matches("0x"), 16).ok()? & ATF_COM != 0;
        if !complete || *device != interface || address.parse::<Ipv4Addr>().ok()? != ip {
            return None;
        }
        let mut bytes = [0u8; 6];
        let mut parts = mac.split(':');
        for byte in &mut bytes {
            *byte = u8::from_str_radix(parts.next()?, 16).ok()?;
        }
        (parts.next().is_none() && bytes != [0; 6]).then_some(bytes)
    })
}

#[cfg(test)]
mod tests {
    use std::net::Ipv4Addr;

    use super::{default_gateway, fingerprint, gateway_mac, known_gateway};

    const ROUTE: &str = "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT
wlan0\t00000000\t0101A8C0\t0003\t0\t0\t600\t00000000\t0\t0\t0
eth0\t00000000\t0100000A\t0003\t0\t0\t100\t00000000\t0\t0\t0
eth0\t0000000A\t00000000\t0001\t0\t0\t100\t00FFFFFF\t0\t0\t0
";

    const ARP: &str = "IP address       HW type     Flags       HW address            Mask     Device
10.0.0.1         0x1         0x2         02:00:5e:10:20:30     *        eth0
192.168.1.1      0x1         0x2         aa:bb:cc:dd:ee:ff     *        wlan0
10.0.0.9         0x1         0x0         00:00:00:00:00:00     *        eth0
";

    #[test]
    fn the_fingerprint_matches_the_test_vector() {
        // docs/test-vectors/v1/derive.json, lan_fingerprint.
        assert_eq!(
            fingerprint([0x02, 0x00, 0x5e, 0x10, 0x20, 0x30]),
            "fe81c669cb0dd2c756069980a9b8343e"
        );
    }

    #[test]
    fn the_lowest_metric_default_route_and_its_complete_neighbour_are_used() {
        let (interface, gateway) = default_gateway(ROUTE).expect("a default route");
        assert_eq!(
            (interface.as_str(), gateway),
            ("eth0", Ipv4Addr::new(10, 0, 0, 1))
        );
        assert_eq!(
            gateway_mac(ARP, &interface, gateway),
            Some([0x02, 0x00, 0x5e, 0x10, 0x20, 0x30])
        );
        assert_eq!(
            gateway_mac(ARP, "wlan0", gateway),
            None,
            "another interface's entry doesn't count"
        );
        assert_eq!(
            gateway_mac(ARP, "eth0", Ipv4Addr::new(10, 0, 0, 9)),
            None,
            "incomplete entries don't count"
        );
    }

    #[test]
    fn a_gateway_without_an_address_or_a_mac_is_unknown() {
        let router = [Ipv4Addr::new(192, 168, 1, 1)];
        let mac = [0x02, 0x00, 0x5e, 0x10, 0x20, 0x30];
        assert_eq!(known_gateway(&router, mac), Some(mac));
        assert_eq!(known_gateway(&router, [0; 6]), None);
        assert_eq!(known_gateway(&[], mac), None, "only an IPv6 gateway");
    }

    /// The system's own tools must name the same router. GitHub's machines have one; elsewhere (a computer that's
    /// offline, or behind a VPN) there may be none to compare.
    #[cfg(any(target_os = "macos", target_os = "windows"))]
    #[test]
    fn the_gateway_is_the_one_the_systems_own_tools_name() {
        let theirs = system_gateway_mac();
        assert!(
            theirs.is_some() || std::env::var_os("GITHUB_ACTIONS").is_none(),
            "the system's tools name no gateway"
        );
        assert_eq!(super::current(), theirs.map(fingerprint));
    }

    #[cfg(target_os = "macos")]
    fn system_gateway_mac() -> Option<[u8; 6]> {
        let route = output("route", &["-n", "get", "default"])?;
        let gateway = route
            .lines()
            .find_map(|line| line.trim().strip_prefix("gateway: "))?;
        let arp = output("arp", &["-n", gateway])?; // "? (192.168.1.1) at 2:0:5e:10:20:30 on en0 …"
        parse_mac(arp.split(" at ").nth(1)?.split_whitespace().next()?, ':')
    }

    #[cfg(target_os = "windows")]
    fn system_gateway_mac() -> Option<[u8; 6]> {
        let script = "$r = Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | \
            Select-Object -First 1; (Get-NetNeighbor -InterfaceIndex $r.InterfaceIndex -IPAddress $r.NextHop).LinkLayerAddress";
        parse_mac(
            output("powershell", &["-NoProfile", "-Command", script])?.trim(),
            '-',
        )
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    fn output(program: &str, arguments: &[&str]) -> Option<String> {
        let done = std::process::Command::new(program)
            .args(arguments)
            .output()
            .ok()?;
        String::from_utf8(done.stdout).ok()
    }

    #[cfg(any(target_os = "macos", target_os = "windows"))]
    fn parse_mac(text: &str, separator: char) -> Option<[u8; 6]> {
        let bytes: Vec<u8> = text
            .split(separator)
            .map(|b| u8::from_str_radix(b, 16))
            .collect::<Result<_, _>>()
            .ok()?;
        bytes.try_into().ok()
    }

    #[test]
    fn no_default_route_means_no_fingerprint() {
        let only_local = "Iface\tDestination\tGateway\tFlags\tRefCnt\tUse\tMetric\tMask\neth0\t0000000A\t00000000\t0001\t0\t0\t100\t00FFFFFF\n";
        assert_eq!(default_gateway(only_local), None);
        assert_eq!(default_gateway(""), None);
    }
}
