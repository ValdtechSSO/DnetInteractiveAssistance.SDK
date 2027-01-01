# Source verification

Start from an approved commit or compare the downloaded archive against a separately trusted SHA-256. From the extracted root run `python3 release/check.py` with Python 3.11+. The inventory excludes itself. Use a tool that preserves executable bits.

Build directly from the verified ZIP. Git is used to fetch public dependencies. The extracted root does not need a repository or a local commit.

Para un ZIP verifica la huella contra una referencia independiente y ejecuta `python3 release/check.py` antes de compilar. Git se usa para obtener dependencias públicas. Puedes compilar directamente en la carpeta extraída.

Maintainers review changed paths and modes, stage only intended files, run `python3 release/check.py --record` in a clean source checkout and review the resulting diff before committing it. CI runs verification without refreshing the inventory. Use `python3 release/check.py --archive` from a verified clean checkout to create the source ZIP and checksums. No package registry credentials are required.
