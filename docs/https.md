# HomePort's own HTTPS

HomePort can answer on HTTPS itself, with [its own certificates](certificates.md), so it doesn't need another reverse proxy
in front of it. It's **off by default**, and an install behind DSM's reverse proxy, nginx or Caddy never notices it's there.

For now it can only be **tested**: HomePort opens its ports next to the way people reach it now. Nothing sends anyone there,
your proxy keeps working, and browsers aren't told to insist on HTTPS. Making it the way in, with the redirect from plain
http, comes in a later version.

Settings: **Admin > Access > Gate > HTTPS**. Only an Admin can change them, after confirming it's them.

- [The ports](#the-ports)
- [The address HomePort sees](#the-address-homeport-sees)
- [An address of its own](#an-address-of-its-own)
- [Changing it safely](#changing-it-safely)
- [What HomePort connects to](#what-homeport-connects-to)
- [Host networking](#host-networking)
- [Signing in when the name doesn't work](#signing-in-when-the-name-doesnt-work)
- [What it answers](#what-it-answers)
- [Checklist before relying on it](#checklist-before-relying-on-it)

## The ports

| Port inside | For | Published in Compose, for example |
| --- | --- | --- |
| `8443` | HTTPS | `"8444:8443"` to test, `"443:8443"` later |
| `8081` | Plain http, which will only send people to HTTPS | `"8082:8081"` to test, `"80:8081"` later |
| `8080` | The http port your proxy uses, as before | `"127.0.0.1:8090:8080"`, unchanged |

Publish the first two once, in the Compose file. Until HTTPS is on, nothing answers there. The page changes the numbers
inside, and says when a port can't be opened (another program has it, or HomePort isn't allowed to use it). That never stops
HomePort from starting, or its http port from working.

While testing on another port, a link that HomePort sends you to, such as its sign-in page, can lead to the public address
again, and so back through the proxy. To stay on HomePort's own port, sign in at `https://<name>:<test port>/signin` first. With
[an address of its own](#an-address-of-its-own) and a hosts file entry for the names on one computer, you test exactly what
people will get later.

DSM itself has 443 and 80, so on a Synology NAS HomePort can't be published on those without
[an address of its own](#an-address-of-its-own).

## The address HomePort sees

LAN rules, LAN-only apps, tokens limited to a network and sign-in limits all go by the visitor's address. On its own ports
HomePort believes nobody about that: `X-Forwarded-For` and the like are dropped, and the address is the connection's.

Docker and home routers sometimes put **their own** address there instead of the visitor's. That's a private address, so
somebody from the internet would look like somebody at home. HomePort therefore treats these as **unknown**:

- a trusted proxy's address, and the server's or container's own;
- the gateways in the route table, and the first address (`.1`) of each network the server is on;
- in a container, every address in its own Docker networks, except in the network of
  [an address of its own](#an-address-of-its-own);
- a private address that **passes on other people's requests** (it sends `X-Forwarded-For`, `Via` or the like) without being
  a trusted proxy, until an hour after the last such request. That's another reverse proxy or a tunnel at home, and its
  visitors may come from anywhere.

An unknown visitor never counts as at home. They can still sign in, and get everything their account may open. Your apps get
`192.88.99.1` as their address, in `X-Forwarded-For` and `X-Real-IP`: a public address that belongs to nobody, so an app that
lets people at home in without a password doesn't take them for one.

A tunnel that sends nothing about its visitors can't be told from a person at home. Let every tunnel and proxy come in on
the **http port**, as a [trusted proxy](deploy.md#address-and-network), and not on HomePort's own HTTPS.

The HTTPS page shows what HomePort sees for you and for the latest visitors, and why someone is unknown. The API has the
same: `GET /api/admin/v1/https` and `/https/visitors`.

**The page names an address that passes on other people's requests?** If it's your proxy or tunnel, send it to HomePort's
http port and add its address under Trusted proxies on Admin > Address and network. If you don't know it, find out what it is.

**You're at home and unknown?** Two usual reasons:

- **The name leads through the router.** Your home DNS gives HomePort's name your public address, so the router sends the
  connection back in and puts its own address on it (hairpin NAT). Let your home DNS answer HomePort's names, and those of
  your apps, with HomePort's address at home. A wildcard record for the domain does it in one go.
- **Docker hides it.** Docker's `userland-proxy` and rootless Docker do. Then use
  [an address of its own](#an-address-of-its-own).

## An address of its own

The container can have its own address on your network next to its Docker network, with a `macvlan` or `ipvlan` network. Then
it has its own ports 443 and 80, and sees everybody's real address. This is what to do on a NAS whose own web server has 443.

**Your network admin (perhaps you, on the router) reserves:** one free address outside the DHCP range, and the DNS records or
port forwards that lead to it. Only add the port forwards when HTTPS is tried and you want people to come in that way.

```yaml
services:
  homeport:
    environment:
      # Only the proxy's side and the container itself: not on the address below.
      ASPNETCORE_URLS: http://10.250.80.10:8080;http://127.0.0.1:8080
    sysctls:
      net.ipv4.ip_unprivileged_port_start: 0   # HomePort isn't root, and uses 443 and 80
    networks:
      # Docker before version 28 takes the default route of the network whose name comes first in the alphabet.
      a-lan:
        ipv4_address: 192.168.1.250
        gw_priority: 1                          # Docker 28 and later; remove this line before that
      homeport:
        ipv4_address: 10.250.80.10

networks:
  a-lan:
    name: a-lan
    driver: macvlan
    driver_opts:
      parent: eth1                              # the server's network interface
    ipam:
      config:
        - subnet: 192.168.1.0/24
          gateway: 192.168.1.1
          ip_range: 192.168.1.250/32            # so Docker gives out nothing else there
  homeport:
    ipam:
      config:
        - subnet: 10.250.80.0/24
          gateway: 10.250.80.1
```

All of it is an example: put in your own addresses and interface. The network's subnet and gateway are those of your home
network. Then, on the HTTPS page, set the ports to **443** and **80** and choose the address under **Only on this address**.

**What changes, and what to do about it:**

- **The default route has to be the LAN's**, or answers to visitors from the internet go out the wrong way. Check it:

  ```bash
  sudo docker run --rm --network container:homeport alpine ip route
  ```

  The line with `default` has to name your router. If it doesn't, on Docker before 28, give the LAN network a name that comes
  first in the alphabet (that's why it's `a-lan`).
- **Published ports can stop working.** With the default route on the LAN, `127.0.0.1:8090` on the server may not lead to
  the container any more (seen with Docker 24), and a proxy on the server answers `502`. Point the proxy straight at the
  container's Docker address, here `http://10.250.80.10:8080`. It still arrives from the network's gateway, so the trusted
  proxy stays the same. **Without that, there is no way back over the old proxy**, so do and try this first.
- **The server and the container can't reach each other on the LAN address** when both use the same network interface. That's
  how macvlan and ipvlan work. Everything HomePort opens at the server's own LAN address then stops: apps, sign-in, widgets,
  mail. **What HomePort connects to** on the HTTPS page [lists what that is](#what-homeport-connects-to). Three ways out:
  - Put the LAN network on **another interface** than the one with the server's usual address, if it has two. The traffic then
    goes over the switch and nothing has to change. Both cables have to be in the same network.
  - Use the Docker network's gateway instead of the server's address, here `10.250.80.1`.
  - For names that lead to the server, give the container another answer:
    `extra_hosts: ["files.example.com:10.250.80.1"]`.
- **The http port must not answer on the LAN address**, or anyone at home could go round the proxy. HomePort closes it there as
  soon as the address is chosen on the page, also while HTTPS is off, and on the same network card's other addresses, such as
  its IPv6 ones. `ASPNETCORE_URLS` above does it before that too. The two work
  together: HomePort opens its HTTPS ports next to the addresses in `ASPNETCORE_URLS`.
- An address in `ASPNETCORE_URLS` that the container doesn't have keeps HomePort from starting. So both have to be fixed
  with `ipv4_address`, and the healthcheck needs the `127.0.0.1` one.

## Changing it safely

Choosing or changing the address, turning HTTPS off and changing its port all close a way into HomePort, perhaps the one you
came in by. So they undo themselves after two minutes unless you confirm on Admin > Address and network that HomePort still
opens. Only a new connection counts for that. HomePort ends those on a port that closes at once. The others
close when nothing is using them, so nobody's download or app is cut off there.

When the change closes the address you have the page open at, the page says so before you save, and names the address to
open next. After saving it links there. Leave it alone and it comes back by itself once the change is undone.

**Locked out anyway?** On the server:

```bash
docker exec homeport dotnet HomePort.Web.dll admin reset-https
```

It turns HomePort's own HTTPS off and lets the http port answer on every address again, as before you started. A running
HomePort notices within seconds. If `ASPNETCORE_URLS` limits the http port, that still counts.

## What HomePort connects to

Try this on the HTTPS page before the container gets an address of its own, and again after. Fill in the server's own addresses,
all of them if it has more than one network interface, and choose **Check now**. HomePort opens a connection to the enabled
apps of the gate, the widgets and calendar feeds that are on, the directory, single sign-on, mail, the plugins and the security alerts,
and closes it again. It shows:

- what can't be reached now, and why;
- what is **on this server**, by address or by a name that leads there. That's what stops when both share a network
  interface;
- whether each of those also answers at Docker's gateway, and the `extra_hosts` lines for the names that do.

**Docker's gateway** is the server, as seen from HomePort's Docker network. A container with an address of its own often has no
route that names it, because its default route goes to your router. HomePort then assumes the first address of the Docker network, says so, and only
suggests it when something of yours on the server really answers there. An answer at a port that routers use too, such as 443,
doesn't count for that. It suggests nothing when none of the server's addresses is in a network of the container, because it can't tell
Docker's gateway from your router then. That's usual before the container has an address of its own. If HomePort can't tell, look
it up on the server:

```bash
docker network inspect homeport --format '{{(index .IPAM.Config 0).Gateway}}'
```

An app that answers here can still refuse HomePort for another reason, such as its certificate: the check only connects.
It doesn't look at apps that people's browsers open directly, such as tabs that aren't in the gate, or at sites on the internet
that HomePort knows by itself, such as Plex and Trakt.

## Host networking

`network_mode: host` also shows real addresses, but is the second choice. Containers can't reach each other by name any more,
HomePort's http port is open to the whole network unless `ASPNETCORE_URLS` limits it, and 443 and 80 are the server's own, which
DSM has taken.

## Signing in when the name doesn't work

If the public name, its DNS or its certificate is broken, open the server's address at home, for example
`https://192.168.1.250` or `https://192.168.1.10:8444`. HomePort shows its own pages there, not your apps, and only to visitors it
knows are at home. The browser warns about the certificate, because no authority signs one for such an address. HomePort made it
itself.

With an address of its own, HomePort knows which one that is. Otherwise fill in **This server's address at home**.

## What it answers

- Only HomePort's own names and those of the enabled apps in the gate. Any other name gets no certificate and no page, whatever
  `HomePort__UnknownHosts` says.
- TLS 1.2 and 1.3, HTTP/1.1 and HTTP/2, WebSockets included.
- The best stored certificate for the name (docs: [Certificates](certificates.md)). A new or renewed one is used from the next
  connection on, without a restart, and a removed one isn't used any more within seconds. Without one, HomePort makes one up,
  and the browser warns.
- At most 500 connections per address and 4096 in all, with some more kept for people at home. Visitors whose address is unknown
  share three quarters of them. Setting up a secure connection may take 5 seconds at most. A connection that sends far too
  many requests gets `429`.
- No HSTS while it's only tested, so going back never locks anyone out. HomePort also takes it out of your apps' answers there.

A [restored backup](backup.md) doesn't change any of this: the ports and the address belong to the server.

## Checklist before relying on it

HomePort can't try these from inside. Do them while it's being tested:

1. **The way back works:** with everything set up, HomePort still opens through the old proxy.
2. **HTTPS answers:** the page says **Testing**, and `https://` with the name and the test port opens HomePort without a warning. From
   outside, use a phone on mobile data and a temporary port forward.
3. **From the internet you're not at home:** the page shows your public address, or "unknown". If it shows a private address
   without a warning, stop: your router hides visitors in a way HomePort can't see. Don't use LAN rules then.
4. **At home you are:** it shows your own device's address and "at home".
5. **The http port is closed on the LAN address:** `curl http://192.168.1.250:8080/healthz` from another device fails. If the server
   has IPv6 there too, try that address as well: `curl "http://[2001:db8::250]:8080/healthz"`.
6. **What HomePort connects to** on the HTTPS page finds nothing that can't be reached. **The apps still open**,
   and so do the directory, single sign-on, the widgets and mail.
7. **The address for emergencies works:** `https://` with the address, from a device at home.
8. **After a restart of the container and of the server**, all of this again. The default route above all.
