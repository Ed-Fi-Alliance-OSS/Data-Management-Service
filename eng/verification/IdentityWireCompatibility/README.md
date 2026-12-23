# Identity wire contract review records

When the identity contract version is incremented, the gate compares the last published baseline with the served document, and the published package with the packed one: its provider surface, its XML documentation and its declared dependencies.
Each difference that is not a hard failure needs a review record entry in `<published>-to-<current>.json` in this directory.
The published version compared against is the highest one on the feed that is not greater than the contract version, so an increment on a servicing branch is compared with the last release of its own line rather than with a newer line's release.

```json
{
  "from": "1.0.0",
  "to": "1.1.0",
  "reviewed": [
    { "pointer": "/paths/~1identities/post/summary", "change": "changed", "reason": "Who reviewed what, and why it is compatible." }
  ]
}
```

The pointer names the difference:

- a JSON pointer into the served document, such as `/paths/~1identities/post/summary`;
- `SURFACE:<line>` for a provider surface line;
- `XMLDOC:<member id>` for one member's XML documentation, such as `XMLDOC:T:EdFi.DataManagementService.Identity.IIdentityService`;
- `DEPENDENCY:<target framework> | <package id>` for one declared dependency.

The change is `added`, `removed` or `changed`.
An entry must match a difference exactly by pointer and change.
An entry that matches no difference is stale and fails the gate.
The gate's failure message lists each difference as its change and pointer, so an entry can be copied from it.

Hard-fail categories cannot be waived, and an entry naming one does not help.
In the served document, they are changes to a request body, request parameter or request media type of an existing operation, changes to a response schema, status code, media type, header or problem type of an existing operation, changes to security, and removed paths or operations.
A `$ref` that is not a local pointer into `#/components/<group>/<name>` fails too, whether or not it changed, because the gate cannot classify what it points at.
In the provider surface, they are removed or changed lines, any line the gate cannot classify, and, on a type that was already published, new interface members without a default implementation, new abstract members, new required members and a private protected abstract member that closes the type to outside derivers.

## The one break exception

The gate accepts one hard-fail change and no other: the create response moved from `200` to `201 Created`, which the ODS/API 7.3.2 runtime returns ([decision](https://edfi.atlassian.net/browse/DMS-1678?focusedCommentId=100892)).
The release-gate maintainer's approval of this exception is pending; each entry's `approval` field says so, and the approving comment must be cited there before merge.
The gate checks the technical match below, not that approval.
`1.0.0-to-2.0.0.json` records it in an `approvedBreaks` list beside `reviewed`, with one entry for `removed /paths/~1identities/post/responses/200` and one for `added /paths/~1identities/post/responses/201`.
Each entry carries its `decision`, its `approval`, a `reason`, and in `expected` the complete response object: the published `200` and the served `201`.

The gate accepts the two findings only when all of these hold:

- the published version is `1.0.0` and the contract version is `2.0.0`;
- both findings are present and both entries are listed, so neither half passes alone;
- each finding's object equals its `expected` object, compared with keys in ordinal order.

Any other entry in `approvedBreaks`, any other version pair, and any other hard-fail difference still fails, and an entry in `reviewed` that names either finding is refused as a waiver.
The break is defined in `$script:ApprovedWireBreak` in `IdentityWireContract.psm1`, so a later break needs its own reviewed change there.

An interface member with a default implementation is inherited by every existing provider, so it needs an entry like any other addition.
The members of a type that was not published before need entries, not a new contract, because no existing provider implements, derives from or constructs that type.
A change to the XML documentation or the dependencies needs an entry, because the contract's rules live in that documentation and a dependency changes what every implementer inherits.
Example validation is never an approval path.
