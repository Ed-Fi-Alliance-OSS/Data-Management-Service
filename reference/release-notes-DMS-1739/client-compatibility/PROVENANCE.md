# Provenance of the DMS-1732 release-examples kit

The files in [kit/](kit/) are the unmodified contents of a Jira attachment. They are not edited in this
repository. Cases the kit cannot express are kept in a separate folder (step 1.2 of the DMS-1739 plan).

## Source

| Item | Value |
| --- | --- |
| Jira issue | [DMS-1739](https://edfi.atlassian.net/browse/DMS-1739) |
| Comment | [100723](https://edfi.atlassian.net/browse/DMS-1739?focusedCommentId=100723), "DMS-1732 write examples for the 8.1.1 release notes" |
| Attachment ID | 41529 |
| File name | `DMS-1732-release-examples.zip` |
| Attached | 2026-12-03T18:13:47.567-0600 |
| Size and type reported by Jira | 7,333 bytes, `application/zip` |
| Archive SHA-256 | `666902724fc21f75046b8e667d03e490b2cfd5345772bd1fe2bd2257c53aa8b0` |

The archive was downloaded on 2026-12-15 and extracted with Python's `zipfile` module. The archive itself is
not committed.

## Archive contents

| File | Size (bytes) | Timestamp in archive | CRC-32 | SHA-256 |
| --- | --- | --- | --- | --- |
| `README.md` | 4,512 | 2026-12-03 18:12:10 | `0d733215` | `5be0285aebdae60c00deddd6321f42398b7b311c18f82769d7c12b94793fbf44` |
| `replay.py` | 3,559 | 2026-12-03 18:10:20 | `05e2f5c4` | `193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236` |
| `8.1.0.jsonl` | 12,479 | 2026-12-03 18:10:44 | `f5f8b14c` | `6e925fd5aaf6f7588b8c0a5c16127b41e85d622f58e184dbfea001a691fa8a2b` |
| `updated.jsonl` | 12,874 | 2026-12-03 18:08:28 | `83a996a8` | `3b41c6c7c9909a7e9ccf58b7da35174d20aaa33d37eb1296bccf9054e2c6644f` |

All four files use LF line endings. The repository's `.gitattributes` sets `* text eol=lf`, so a checkout on
any platform reproduces these bytes.

## Builds recorded by the kit

Taken from [kit/README.md](kit/README.md), not re-run here.

| Transcript | Build from source | Git revision | Exchanges |
| --- | --- | --- | --- |
| [8.1.0.jsonl](kit/8.1.0.jsonl) | `v8.1.0` release tag | `59937bba526a39526649b0071ceb3342ab359387` | 27 |
| [updated.jsonl](kit/updated.jsonl) | DMS-1732 branch | `cff20982dae1e34187417183acd3943bf9ca1f20` | 26 |

Both runs used PostgreSQL 18.6, the repository's DS 5.2 E2E environment, and the Ed-Fi, Sample, TPDM and
Homograph schema packages at version `1.0.335`.

## Checking the files

From the repository root, in Bash:

```bash
sha256sum -c <<'EOF'
5be0285aebdae60c00deddd6321f42398b7b311c18f82769d7c12b94793fbf44  reference/release-notes-DMS-1739/client-compatibility/kit/README.md
193aa0baeb2b3b9c185cceffcaf0986c61159924d523798ab78ccceaaecd3236  reference/release-notes-DMS-1739/client-compatibility/kit/replay.py
6e925fd5aaf6f7588b8c0a5c16127b41e85d622f58e184dbfea001a691fa8a2b  reference/release-notes-DMS-1739/client-compatibility/kit/8.1.0.jsonl
3b41c6c7c9909a7e9ccf58b7da35174d20aaa33d37eb1296bccf9054e2c6644f  reference/release-notes-DMS-1739/client-compatibility/kit/updated.jsonl
EOF
```

Every line must report `OK`. Each results record that runs `kit/replay.py` states these digests as checked
before its run.
