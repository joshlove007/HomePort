# Certificates

*Admin › Access › Gate › Certificates* (`/admin/gate/certificates`, Admins only) keeps the certificates HomePort serves
itself, and decides which address uses which.

> They're only used by [HomePort's own HTTPS](https.md), which is off by default. A reverse proxy in front of HomePort keeps
> serving its own certificate.

These aren't the CA certificates HomePort uses to check *other* servers. Those are on the Homepage and Sign-in pages.

## Add one you have

**Add certificate › I have a certificate and its key** takes:

- **PEM**: the certificate with its intermediates (often `fullchain.pem`), and the key in the same file or a second one
  (often `privkey.pem`). A key with a passphrase works; type it in Password.
- **PFX** (`.pfx`, `.p12`) with its password.

HomePort uses the password once and doesn't keep it. Before it saves anything it checks that the key belongs to the
certificate, that the certificate is valid today, meant for websites and has host names in it, and that the key is one
browsers accept: RSA from 2048 to 8192 bits, or ECDSA P-256, P-384 or P-521. A file can be 64 KB at most.

Every intermediate must really have signed the one before it, not just have the right name. HomePort can check RSA, RSA-PSS
and ECDSA signatures with SHA-256, SHA-384 or SHA-512, and says so when it meets another kind. A root certificate in the file
is left out: devices use their own copy. A **self-signed** certificate, or one from a
**private authority**, is fine, but every device has to trust it first, and the page says so. The same warning shows for a
public certificate whose intermediates are missing: **Add intermediates** in its menu takes them (often `chain.pem`), with
no key, and keeps the certificate as it is. One that continues the chain HomePort has can be added by itself. Uploading the same certificate again with its full chain does that too.

The last chain that leads to an authority HomePort trusts is the one it uses, longer or shorter: some authorities offer
two, and the longer one may go through an older root that expires first. A chain that doesn't lead there never replaces
one that does. For an authority HomePort doesn't know it can't tell whether a chain is complete, so there one with
nothing new in it is refused. The page says when it kept the chain it had, and why.

One upload can have one key or file with a password, and HomePort reads one upload at a time, because opening a password
is slow on purpose.

**Uploading a key needs HTTPS** (or HomePort opened on the server itself, for example through an SSH tunnel). Over plain
HTTP anyone on the way could read it, so the page doesn't offer it. Make a signing request instead.

## Or let HomePort make the key

**Add certificate › Make a key and a signing request** makes a new ECDSA P-256 key and a signing request (CSR) for the
names you type. Send the request to your certificate authority, then choose **Finish signing request** and put in the
certificate they send back. Only the request and the certificate travel, and both are public, so this is safe over plain
HTTP too.

- Names are DNS names, 100 at most. `*` only works as the whole first label, as in `*.example.com`.
- The certificate must be made from that very request and have every name you asked for. It may have more.
- HomePort keeps a waiting key for 30 days, then deletes it with the request.

## Replace or remove

- **Replace** and **New signing request** are in a certificate's menu. The old one stays as the **previous** certificate.
  It's used when the new one can't be, for example because its key file is damaged, or once the new one has expired while
  the previous one hasn't.
- **Delete the previous one** drops that way back and deletes its key. Do this when a key may have leaked.
- **Remove** deletes the certificate and all its keys. HomePort can't bring a key back.
- **The last valid certificate for HomePort's own public name** stays while its own [HTTPS](https.md) is on, also when you replace
  it twice by one for other names. If none is valid, the last one HomePort has the key of stays, so it can still be renewed. Add another one for that name first, or
  turn HTTPS off. For your apps' names the page only warns that nothing else is valid there.

If someone changed a certificate after you opened the page, HomePort refuses your change and shows how it is now, so an
old page can't delete a newer key.

Every change on the page needs an Admin who [confirms it's them](sso.md#confirming-sensitive-actions). The command line and
agents can't change certificates. The only API token that can is Rigging's, and only [its own](#certificates-from-rigging).
The audit log (*Certificates*) has each change with its names, issuer, end date and
fingerprint, never a key or password.

## Certificates from Rigging

Rigging can get certificates for HomePort and renew them by itself. HomePort makes the key and gives Rigging a signing
request. Rigging has it signed and sends back the certificate, so it never has the key.

To allow it, tick **Get certificates for HomePort** (`certificates:write`) on Rigging's service token under *Admin › Access ›
API tokens*, and confirm it's you. Rigging can then only change the certificates it added. They're on the page with a note
that they're Rigging's, and HomePort doesn't renew or replace them itself. An alert goes out for every certificate with a
new name. The one for a renewal can be switched off under *Security alerts*.

The calls are in [the admin API](admin-api.md#certificates).

## Which certificate a name uses

The page lists HomePort's own names (`HomePort__PublicUrl` and `HomePort__AdditionalHosts`) and the hosts of the apps
the gate serves, with the certificate each one uses and why. When several cover a name, the first rule that tells them
apart decides:

1. **One that's valid now goes before one that isn't**, even before one an Admin chose. An expired certificate is only
   used when nothing valid covers the name. The choice is kept, so it wins again by itself once its certificate is valid.
2. The one an Admin **chose for that name**.
3. The one an Admin set to **use first**.
4. One an Admin **added by hand**.
5. One with the **exact name** before a wildcard.
6. The one that **lasts longest**.

A wildcard covers one label: `*.example.com` covers `app.example.com`, but not `example.com` or `a.b.example.com`.

## Where the keys are

In `<data>/tls/` (mode 700, files 600), with two files per certificate: the key, encrypted with the Data Protection keys
in `<data>/keys/`, and the public certificate with its intermediates. The file names are random. The database only
holds what you see on the page.

- **HomePort's backups and exports never include `tls/`**, not even an export with the key ring.
- **A copy of the whole data folder does**, and `keys/` next to it can decrypt it. Leave `tls/` out of file backups, and
  only `tls/`: without `keys/` every stored secret is lost. [Deploy](deploy.md#10-backups) has a command that does this.
- **Snapshots keep deleted keys.** If the NAS makes snapshots of the data folder, a removed key is still in the older
  ones. After a leak, get a new certificate with a new key and have the old one revoked; don't rely on deleting it.

## After a restore

- **On the same server** the keys are still in `tls/`, so certificates the restored database knows work as before.
  Certificates added since the backup aren't on the page any more. HomePort moves their keys to a folder with the date,
  `tls/aside-2026-12-31/`, and the page says so. If you undo the restore they come back by themselves. They're
  deleted once HomePort has run on 30 more days. It counts the days instead of comparing dates, so a clock that's wrong for
  a moment doesn't cost you a key.
- **On a new server** the page lists the certificates as *Needs its certificate again*. Use **Replace** or **New signing
  request** for each one.

Code: `src/HomePort.Web/Certificates/` and `Components/Admin/CertificatesPage.razor`.
