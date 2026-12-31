# AVIF：支持情况与已知缺口

条目约定（“不支持”“门面不提供”“未调优”）和跨格式的门面限制见 [总览](../known-gaps.md)。表中 ✅ 支持，⚠️ 部分支持（见说明），❌ 不支持。

## 支持情况

### 解码

| 功能 | 状态 | 说明 |
|---|:-:|---|
| AV1 Main / High / Professional，8 / 10 / 12 位，4:2:0 / 4:2:2 / 4:4:4 / 4:0:0，有损和无损 | ✅ | 平面与 dav1d 逐位一致，见 [包 README](../../src/Sdcb.SimdCodecs.Avif/README.md) |
| 网格、叠加、分层、alpha（直通、预乘）、`avis` 动画、增益图、胶片颗粒 | ✅ | |
| 恒定亮度等矩阵（`matrix_coefficients` 10、11、13、14、15） | ❌ | 抛 `InvalidDataException`，不输出错误的颜色 |

### 编码

| 功能 | 状态 | 说明 |
|---|:-:|---|
| 8 / 10 / 12 位 × 4:2:0 / 4:2:2 / 4:4:4 / 4:0:0 × 有损 / 无损 | ✅ | profile 自动选择；默认 8 位输入存 8 位，16 位输入有损存 10 位、无损存 12 位 |
| 质量 0–100，力度 0–9 | ✅ | 默认质量 60、力度 4；质量刻度与 libavif 接近 |
| alpha | ✅ | 默认无损；`AlphaQuality` 可降级；`PremultiplyAlpha` 存预乘颜色；全不透明时不写 alpha |
| 直接编码 YCbCr 平面 | ✅ | `AvifEncoder.EncodePlanes`，与 `TryDecodePlanes` 对称 |
| ICC、Exif、XMP、`clli`、原色和传递函数（含 PQ / HLG 标记） | ✅ | 只写标记，不改像素 |
| 方向 | ✅ | 静态图写 `irot` / `imir`，动画直接旋转像素；写出的 Exif 方向都是 1 |
| `avis` 动画：帧间预测、alpha 轨、逐帧时长、循环次数、关键帧间隔 | ✅ | 每帧只参考前一帧 |
| 屏幕内容的 palette | ✅ | 自动判断是否启用 |
| 网格拼图、增益图、分层、胶片颗粒 | ❌ | |
| limited range，BT.601 / BT.2020 / identity 以外的矩阵 | ⚠️ | RGB 输入固定用 full range；`EncodePlanes` 可以标注任意矩阵 |
| IntraBC、环路恢复、量化矩阵、分段与自适应量化、复合预测、OBMC、warp | ❌ | 码流合法，只是压缩率还有空间 |

### 门面与性能

| 功能 | 状态 | 说明 |
|---|:-:|---|
| `ImageCodecs.Encode` / `CreateEncoder` | ✅ | 默认注册 |
| 流式编码 | ❌ | 整幅缓冲，`IsStreaming` 为 `false` |
| 编码已调优 | ⚠️ | 压缩率好，速度落后，见下 |

## 已知缺口与局限

- **编码速度落后于 libaom。** 10 张约 0.5 MP 的照片、单线程：默认力度 4 对 libavif + libaom speed 6（`tune=psnr`）的 BD-rate 为 PSNR-Y −3.6%、SSIM-Y −0.3%，CPU 时间约为它的 1.9 倍；力度 3 体积持平，CPU 时间相近。低力度一端差距最大：libaom speed 8 用我们力度 1 的约三分之二的 CPU 时间就达到相近的体积（+6.7% 对 +6.3%），我们也没有与 speed 9（+15.0%，约为力度 0 的五分之一时间）对应的档位。这些数字是在机器有其他负载时测的，体积可靠，时间仅供参考，见 [基准结果](../../benchmarks/Sdcb.SimdCodecs.Avif.Benchmarks/results/07-2026-12-31-encoder-first.md)。
- **PSNR 与 SSIM。** 编码器按平方误差做决策，没有感知调优；libaom 默认的 tune 在 SSIM 上与我们默认力度基本持平。
- **动画只有一个参考帧。** 3 段测试序列上，默认力度对 libaom speed 6 的体积为 +4% 到 +21%，缩放类画面最差。
- **RGB 的“无损”以 12 位为上限。** AV1 最多 12 位，16 位输入先舍入到 12 位；之后再编码、解码不再变化。
- **RGB 无损必须是 4:4:4。** 与色度降采样同时指定时抛 `ArgumentException`；需要 4:2:0 / 4:2:2 的无损时用 `EncodePlanes`。
- **尺寸上限**与解码器相同：单边 65535，总计 2^28 像素。
