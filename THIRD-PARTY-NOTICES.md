# Third-party notices

AgentDesk contributor code is distributed under the [MIT License](LICENSE). The following components carry their own notices.

| Component | Attribution | Where to find its terms |
| --- | --- | --- |
| .NET host, .NET, ASP.NET Core and Windows Desktop runtimes | Microsoft Corporation and contributors | The binary release carries the Microsoft runtime distribution's `.runtime/LICENSE.txt`, `.runtime/ThirdPartyNotices.txt` and applicable framework notices. The source ZIP contains no Microsoft runtime binaries. |
| TermWrap | Copyright © 2022 llccd and the other contributors | [Upstream MIT notice](vendor/termwrap/LICENSE-TermWrap.txt) |
| Zydis | Copyright © 2014–2024 Florian Bernd and Joel Höner | [Upstream MIT notice](vendor/termwrap/LICENSE-Zydis.txt) |
| Zycore | Copyright © 2018–2024 Florian Bernd and Joel Höner | [Upstream MIT notice](vendor/termwrap/LICENSE-Zycore.txt) |

The optional Windows client backend bundles the unmodified TermWrap v0.7 release and its Zydis library (including Zycore). That backend changes session-limit behavior in the running service’s memory while the on-disk Windows service DLL is preserved. Preflight can inspect recorded installations. Both public source and binary ZIPs include the upstream attribution texts and the fixed, hash-verified optional components. The installer requires explicit local administrator authorization. The Windows OS, Remote Desktop Services, the Remote Desktop ActiveX control and Microsoft licensing entitlements remain subject to Microsoft's terms.
