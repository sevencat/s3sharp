# Third-Party Notices

S3Sharp is a rewrite derived from **Means** (https://github.com/AIDotNet/Means).
Behaviour, data formats and algorithms (S3 protocol handling, SigV4, `aws-chunked`,
erasure coding, `xl.meta` layout) are ported from Means. The source is not copied
verbatim: Means targets `net11.0` / C# 14-15, while S3Sharp targets
`net8.0;net10.0` / C# 12.

## Means

```
MIT License

Copyright (c) 2026 Means contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Reference-only sources

`means-src/` and `silo-src/` are reference checkouts excluded from this repository
and from the compile graph. No source file from `silo-src/` (AGPL) may be linked,
vendored or copied into a S3Sharp project.
