// 輝度の位置に対応する最近傍の色差サンプルを選ぶ。
uint2 Ymm4ChromaPosition(uint2 pixel)
{
    // 下寄せの 4:2:0 は輝度の前行を基準にする。先頭行はそのまま使う。
    uint chromaY = BottomSited != 0 && pixel.y > 0 ? pixel.y - 1 : pixel.y;
    return uint2(pixel.x / HorizontalSubsampling, chromaY / VerticalSubsampling);
}
