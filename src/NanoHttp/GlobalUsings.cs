// 项目内默认用 nanohttp 的解析枚举，避免与 System.Net.Http.HttpMethod /
// System.Net.HttpVersion 撞名（二者被 ImplicitUsings 引入）。
global using HttpMethod = NanoHttp.Parsing.HttpMethod;
global using HttpVersion = NanoHttp.Parsing.HttpVersion;
