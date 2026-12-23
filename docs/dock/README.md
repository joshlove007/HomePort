# The Dock protocol has moved

The Dock protocol (the spec for docking apps into a home portal) now lives in its own repository:
**[joshlove007/OwnWaters-Dock](https://github.com/joshlove007/OwnWaters-Dock)**.

| File | What it is |
|---|---|
| [protocol.md](https://github.com/joshlove007/OwnWaters-Dock/blob/main/protocol.md) | The spec |
| [dock-app.schema.json](https://github.com/joshlove007/OwnWaters-Dock/blob/main/dock-app.schema.json) | The manifest's JSON Schema |
| [example-dock-app.json](https://github.com/joshlove007/OwnWaters-Dock/blob/main/example-dock-app.json) | An illustrative manifest |

Revision 1.2.0 moved unchanged at commit
[`c3ec100`](https://github.com/joshlove007/OwnWaters-Dock/tree/c3ec1009da2080882eca171598ea7b14c7799bc6). Changes to the
spec are proposed there as pull requests. How HomePort implements it is in [docking.md](../docking.md).

HomePort's tests keep a copy of the example manifest (`tests/HomePort.Tests/Dock/example-dock-app.json`) to check that
HomePort accepts it.
