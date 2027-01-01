# The public suffix list

`public_suffix_list.dat` is the whole, unchanged list from [publicsuffix.org](https://publicsuffix.org/), private section
included. HomePort uses it to tell whether two addresses belong to one site (`../PublicSuffixList.cs`). It's part of the
build and never downloaded at run time. SHIP has the same file: with different versions, the two apps can disagree.

| | |
|---|---|
| Source | https://github.com/publicsuffix/list |
| Commit | `fb7b2f6c14cfb03225337305b59adbc9a0fadc1e` (2026-12-23) |
| SHA-256 | `7ecd6f01abce58910eafb7c4c6995ef2110c2bb1c492e25744cc0c9f4546d041` |
| Licence | Mozilla Public License 2.0, https://mozilla.org/MPL/2.0/ |

## Updating it

1. Do it together with SHIP, so both apps get the same file.
2. Download https://publicsuffix.org/list/public_suffix_list.dat. The list's maintainers ask people to use that address,
   not GitHub. Change nothing in the file: Git leaves its line endings alone too (`.gitattributes`).
3. Write the new commit, date and hash above put the date in
   `PublicSuffixList.Date`, and the hash and date in `PublicSuffixListTests`.
4. Run those tests. They fail when the file is cut off or has a rule HomePort doesn't know.
