# Contact image font

`Inter-Bold-subset.ttf` is Inter Bold 4.1 (https://github.com/rsms/inter), licensed under the
SIL Open Font License 1.1 (`LICENSE_INTER`), cut down to the characters the contact images
use: printable ASCII, the en dash, the minus sign and the arrows U+2190–U+2199. It was made
with fonttools 4.69.1:

```
pyftsubset Inter-Bold.ttf --unicodes="U+0020-007E,U+2013,U+2212,U+2190-2199" \
  --layout-features='kern' --no-hinting --output-file=Inter-Bold-subset.ttf
```

from `Inter-Bold.ttf` with SHA-256
`288316099b1e0a47a4716d159098005eef7c0066921f34e3200393dbdb01947f`.
