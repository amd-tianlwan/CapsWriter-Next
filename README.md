# CapsWriter-Next

**Windows 语音输入工具**。按住 <kbd>右 Alt</kbd> 或鼠标前进侧键说话，松开后，文字就会出现在光标处。

![从录音到输入，示例文字为“明天下午三点开会，记得带上设计稿。”](docs/images/voice-flow.png)

<table>
  <tr>
    <td width="50%" valign="top">
      <strong>AI 润色</strong><br>
      <img src="docs/images/polish-example.png" width="100%" alt="把一段口述整理成修改首页、测试改动、发送截图三项待办"><br>
      聊天时调整语气，长文分条，终端里只校对。
    </td>
    <td width="50%" valign="top">
      <strong>语音编辑</strong><br>
      <img src="docs/images/edit-example.png" width="100%" alt="选中“明天下午三点开会。”，说“翻译成英文”，原文就会换成英文"><br>
      选中文字，用语音翻译、改写、替换或提问。
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <strong>个人词典</strong><br>
      <img src="docs/images/dictionary.png" width="100%" alt="手动添加 GitHub，自动学习把 Pie Torch 纠正为 PyTorch"><br>
      手动添加人名和术语，或让 AI 从纠错中学习。
    </td>
    <td width="50%" valign="top">
      <strong>音视频转录</strong><br>
      <img src="docs/images/file-drop.png" width="100%" alt="拖入 MP3、WAV、M4A、FLAC、MP4 或 MKV 文件即可转录"><br>
      拖入音视频，导出 TXT、SRT 字幕和 JSON。
    </td>
  </tr>
</table>

长录音自动分段。还支持[过滤旁人的声音](docs/guide.md#过滤旁人的声音)、[搜索听写记录和回放录音](docs/guide.md#语音记录)。

使用本机千问（Qwen3-ASR），下载模型后关闭润色即可**离线听写**。也可以用 DeepSeek Flash 润色，或选 [Codex 直听](docs/guide.md#选择转录方式)（可能在松键前上传录音和选中文字）。

[快速上手](docs/guide.md#第一次使用) · [从源码构建](docs/guide.md#从源码构建) · [使用指南](docs/guide.md) · [数据与隐私](docs/guide.md#数据与隐私) · [MIT 许可](LICENSE) · [第三方声明](THIRD_PARTY_NOTICES.md)
