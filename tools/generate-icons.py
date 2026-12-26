from PIL import Image, ImageDraw, ImageFont

FONT_BOLD = "/System/Library/Fonts/Helvetica.ttc"

def make_icon(fname, label, accent):
    S = 1024
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([32, 32, S-32, S-32], radius=200, fill=255)

    # 深海军蓝纵向渐变底（低亮度，白字高对比）
    grad = Image.new("RGBA", (S, S))
    px = grad.load()
    c_top, c_bot = (26, 34, 56), (14, 19, 33)
    for y in range(S):
        t = y / (S - 1)
        col = tuple(int(c_top[i] + (c_bot[i] - c_top[i]) * t) for i in range(3)) + (255,)
        for x in range(S):
            px[x, y] = col

    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    img.paste(grad, (0, 0), mask)
    d = ImageDraw.Draw(img)

    # 顶部色条（包识别色）
    d.rounded_rectangle([96, 108, 96 + 128, 108 + 22], radius=11, fill=accent)
    # 右上角小字协议标签点阵（3 个小方块暗示协议族）
    for i in range(3):
        x = 828 + i * 32
        d.rounded_rectangle([x, 112, x + 20, 132], radius=4, fill=(accent[0], accent[1], accent[2], 150))

    # 主字标（上半区 y ~ 190..610）
    font_size = 340 if len(label) <= 2 else 280
    f = ImageFont.truetype(FONT_BOLD, font_size, index=1)
    bbox = d.textbbox((0, 0), label, font=f)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    tx = 92
    ty = 360 - bbox[1]  # 视觉中心落在 y≈360

    assert tx + tw < 932, f"{label} 文本超出右内边距: {tx+tw}"
    assert ty + bbox[1] > 165 and ty + bbox[3] < 620, f"{label} 纵向越界: {ty+bbox[1]}..{ty+bbox[3]}"

    d.text((tx, ty), label, font=f, fill=(255, 255, 255, 255))

    # 下半区：水平「数据包流过节点」拓扑链（y=720..800），与文字区完全分离
    # 左侧进包（实心 accent）→ 3 个交换节点（圆环）→ 右侧出包（亮色）
    y_line = 760
    d.line([(110, y_line), (914, y_line)], fill=(accent[0], accent[1], accent[2], 130), width=14)
    node_xs = [150, 340, 530, 720]
    for i, cx in enumerate(node_xs):
        r = 30 if i in (0, len(node_xs) - 1) else 26
        fill = accent if i == 0 else (20, 27, 45)
        d.ellipse([cx - r, y_line - r, cx + r, y_line + r], fill=fill, outline=accent, width=10)
    # 末端箭头（指向右，代表出站/响应）
    ax = 914
    d.polygon([(ax - 20, y_line - 38), (ax + 34, y_line), (ax - 20, y_line + 38)], fill=accent)

    # 底部细条纹
    d.rounded_rectangle([96, 890, 96 + 832, 908], radius=9, fill=(accent[0], accent[1], accent[2], 90))

    # 检查图形最低/最高位置不越界
    assert y_line - 38 > 640 and 908 < 930

    out = img.resize((512, 512), Image.Resampling.LANCZOS)
    out.save(fname, "PNG", optimize=True)
    print(f"{fname}: OK, {tw}x{th} text bbox, no overlap")

make_icon("assets/icons/nanohttp.png", "NH", (96, 125, 255))
make_icon("assets/icons/nanohttp-server.png", "SV", (0, 178, 210))
make_icon("assets/icons/nanohttp-mcp.png", "MCP", (138, 108, 255))
make_icon("assets/icons/nanohttp-opcua.png", "UA", (34, 200, 140))
