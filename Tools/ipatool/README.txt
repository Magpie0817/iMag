ipatool (MIT License)
=====================

ipatool.exe 来自 https://github.com/majd/ipatool （v2.8.1，windows-amd64）。

用它从 App Store 取包、以及下载任意历史版本（--external-version-id）。
Apple 自 2026-08 起要求登录请求带 X-Apple-ActionSignature（私有 CommerceKit / CoreFP
计算的 SAP 签名），缺它只在 403 / 204 / 404 之间轮换且响应体为空 —— ipatool 用
Unicorn 在用户态模拟执行 macOS 上的那套组件来算签名，这部分不重写，直接复用。

libunicorn.dll：ipatool 首次登录要下载的 Unicorn 运行时（2.1.4），预先放在它的缓存目录里，
省掉那次 21 MB 的 GitHub 下载（见 IpaToolService.SeedUnicornRuntime）。

AppleRootCA.cer：Apple Root CA 的 DER 证书（序列号 02，2006-04-25 至 2035-02-09，
SHA-256 B0B1730ECBC7FF4505142C49F1295E6EDA6BCAED7E2C68C5BE91B5A11001F024）。
Apple 的登录服务 gsa.apple.com 用这条根签发，缺少它的 Windows 会判「证书链不受信任」，
ipatool 于是去 www.apple.com 下载证书做兜底（国内被挡成 403）。登录前由
Services/Store/AppleRootTrust 装进当前用户的根证书库，就不需要那次下载了。

原项目版权与许可见 https://github.com/majd/ipatool/blob/main/LICENSE

MIT License

Copyright (c) 2021 Majd Alfhaily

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
