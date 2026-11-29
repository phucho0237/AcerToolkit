# Writes the Acer Toolkit icon as a multi-size 32-bit ICO on stdout.
#   LC_ALL=C awk -f tools/make-icon.awk > src/AcerToolkit.WPF/Assets/icon.ico
# Same drawing as tools/IconGen: a dark rounded square, a red "A" and a white bar, 4x4 supersampled.

function le16(v) { printf "%c%c", v % 256, int(v / 256) % 256 }
function le32(v) { printf "%c%c%c%c", v % 256, int(v / 256) % 256, int(v / 65536) % 256, int(v / 16777216) % 256 }

function inpoly(x, y, n, px, py,    i, j, c) {
    c = 0
    j = n - 1
    for (i = 0; i < n; i++) {
        if (((py[i] > y) != (py[j] > y)) && (x < (px[j] - px[i]) * (y - py[i]) / (py[j] - py[i]) + px[i]))
            c = !c
        j = i
    }
    return c
}

function inrounded(x, y,    l, t, r, b, rad, cx, cy) {
    l = 8; t = 8; r = 248; b = 248; rad = 54
    if (x < l || x > r || y < t || y > b) return 0
    cx = x < l + rad ? l + rad : (x > r - rad ? r - rad : x)
    cy = y < t + rad ? t + rad : (y > b - rad ? b - rad : y)
    return (x - cx) * (x - cx) + (y - cy) * (y - cy) <= rad * rad
}

# Colour of the 256-unit design at (x, y): sets R G B A globals.
function sample(x, y,    f) {
    if (inpoly(x, y, 6, AX, AY)) {
        f = (y - 38) / 176
        R = 255 + (196 - 255) * f; G = 69 + (14 - 69) * f; B = 88 + (42 - 88) * f; A = 255
    } else if (inpoly(x, y, 4, BX, BY)) {
        R = 255; G = 255; B = 255; A = 255
    } else if (inrounded(x, y)) {
        f = (y - 8) / 240
        R = 46 + (16 - 46) * f; G = 49 + (17 - 49) * f; B = 56 + (21 - 56) * f; A = 255
    } else {
        R = 0; G = 0; B = 0; A = 0
    }
}

function image(size,    x, y, sx, sy, s, r, g, b, a, k, ux, uy, row, maskbytes) {
    s = 256 / size
    # BITMAPINFOHEADER
    le32(40); le32(size); le32(size * 2); le16(1); le16(32); le32(0); le32(0); le32(0); le32(0); le32(0); le32(0)
    for (y = size - 1; y >= 0; y--) {
        for (x = 0; x < size; x++) {
            r = 0; g = 0; b = 0; a = 0
            for (sy = 0; sy < 4; sy++) for (sx = 0; sx < 4; sx++) {
                ux = (x + (sx + 0.5) / 4) * s; uy = (y + (sy + 0.5) / 4) * s
                sample(ux, uy)
                r += R * A; g += G * A; b += B * A; a += A
            }
            if (a > 0) { r /= a; g /= a; b /= a }
            a /= 16
            printf "%c%c%c%c", int(b + 0.5), int(g + 0.5), int(r + 0.5), int(a + 0.5)
        }
    }
    maskbytes = int((size + 31) / 32) * 4
    for (y = 0; y < size; y++) for (k = 0; k < maskbytes; k++) printf "%c", 0
}

BEGIN {
    split("128 216 172 128 84 40", t1, " "); split("38 214 214 120 214 214", t2, " ")
    for (i = 0; i < 6; i++) { AX[i] = t1[i + 1]; AY[i] = t2[i + 1] }
    split("98 158 145 111", t3, " "); split("168 168 194 194", t4, " ")
    for (i = 0; i < 4; i++) { BX[i] = t3[i + 1]; BY[i] = t4[i + 1] }

    n = split("16 24 32 48 64 128", sizes, " ")
    le16(0); le16(1); le16(n)
    offset = 6 + 16 * n
    for (i = 1; i <= n; i++) {
        z = sizes[i]
        bytes = 40 + z * z * 4 + int((z + 31) / 32) * 4 * z
        printf "%c%c%c%c", z, z, 0, 0
        le16(1); le16(32); le32(bytes); le32(offset)
        offset += bytes
    }
    for (i = 1; i <= n; i++) image(sizes[i])
}
