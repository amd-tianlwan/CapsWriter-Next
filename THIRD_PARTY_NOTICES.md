# 第三方声明

[MIT 许可证](LICENSE) 适用于 CapsWriter-Next 的原创代码。以下代码及数据保留各自的版权声明和许可。

| 来源 | 在项目中的用途 | 许可和版权声明 |
| --- | --- | --- |
| [CapsWriter-Offline](https://github.com/HaujetZhao/CapsWriter-Offline) | 语音识别、逆文本规范化、热词、默认规则和文本处理的参考实现及移植 | [MIT](third-party/CapsWriter-Offline.txt) |
| [python-pinyin](https://github.com/mozillazg/python-pinyin) | 拼音分词与发音查找 | [MIT](third-party/python-pinyin.txt) |
| [pinyin-data](https://github.com/mozillazg/pinyin-data) 和 [phrase-pinyin-data](https://github.com/mozillazg/phrase-pinyin-data) | `pinyin_dict.json` 和 `phrases_dict.json` | [单字数据](third-party/pinyin-data.txt) · [词组数据](third-party/phrase-pinyin-data.txt) |
| [RapidFuzz](https://github.com/rapidfuzz/RapidFuzz) | 热词匹配中的字符串相似度算法 | [MIT](third-party/RapidFuzz.txt) |
| [zhconv](https://github.com/gumblex/zhconv) | 简繁转换算法 | [MIT](third-party/zhconv.txt) |
| [MediaWiki 转换表](https://github.com/gumblex/zhconv/blob/master/zhconv/zhcdict.json) | [zhcdict.json](src/CapsWriter.Core/Resources/zhcdict.json)，保留上游文件原文，构建时嵌入程序集 | [GPL-2.0-or-later](third-party/zhconv-data.txt) |

## 外部依赖和分发

原生依赖由 [fetch-native.ps1](tools/fetch-native.ps1) 下载，包括 [llama.cpp](https://github.com/ggml-org/llama.cpp)、[ONNX Runtime](https://github.com/microsoft/onnxruntime) 和 [DirectML](https://github.com/microsoft/DirectML)。托管依赖及版本见各项目的 `.csproj`。语音模型和声纹模型单独下载。

分发包含转换表、原生库或其他依赖的构建产物时，请同时核对所含组件的许可、声明和源码提供要求。语音模型与在线服务适用各自的使用条款。
