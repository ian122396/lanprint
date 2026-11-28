"use strict";

// QR Model 2, version 3-L, byte encoding and mask 0. The payloads are ASCII IPv4 URLs.
function drawAddressQr(canvas, address) {
    const size = 29;
    const bits = [];
    const append = (value, length) => {
        for (let i = length - 1; i >= 0; i--) bits.push((value >>> i) & 1);
    };
    if (address.length > 53 || /[^\x00-\x7F]/.test(address)) throw new Error("Unsupported QR address");
    append(4, 4);
    append(address.length, 8);
    for (const ch of address) append(ch.charCodeAt(0), 8);
    append(0, Math.min(4, 440 - bits.length));
    while (bits.length % 8) bits.push(0);
    for (let pad = 236; bits.length < 440; pad ^= 253) append(pad, 8);
    const values = [];
    for (let i = 0; i < 440; i += 8) values.push(bits.slice(i, i + 8).reduce((v, bit) => (v << 1) | bit, 0));

    function multiply(a, b) {
        let product = 0;
        for (; b; b >>>= 1) {
            if (b & 1) product ^= a;
            a = (a << 1) ^ ((a >>> 7) * 285);
        }
        return product;
    }
    let polynomial = [1];
    for (let i = 0, root = 1; i < 15; i++, root = multiply(root, 2)) {
        const next = new Array(polynomial.length + 1).fill(0);
        polynomial.forEach((v, j) => { next[j] ^= v; next[j + 1] ^= multiply(v, root); });
        polynomial = next;
    }
    const remainder = values.concat(new Array(15).fill(0));
    for (let i = 0; i < values.length; i++) {
        const leading = remainder[i];
        polynomial.forEach((coefficient, j) => { remainder[i + j] ^= multiply(leading, coefficient); });
    }
    bits.length = 0;
    values.concat(remainder.slice(-15)).forEach(v => append(v, 8));

    const grid = Array.from({ length: size }, () => new Array(size).fill(null));
    const set = (x, y, black) => { if (x >= 0 && x < size && y >= 0 && y < size) grid[y][x] = Boolean(black); };
    for (let i = 0; i < size; i++) {
        set(6, i, i % 2 === 0);
        set(i, 6, i % 2 === 0);
    }
    for (const [cx, cy] of [[3, 3], [size - 4, 3], [3, size - 4]]) {
        for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) {
            const distance = Math.max(Math.abs(dx), Math.abs(dy));
            set(cx + dx, cy + dy, distance !== 2 && distance !== 4);
        }
    }
    for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++) {
        set(22 + dx, 22 + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
    }
    const format = i => (0x77c4 >>> i) & 1;
    for (let i = 0; i <= 5; i++) set(8, i, format(i));
    set(8, 7, format(6));
    set(8, 8, format(7));
    set(7, 8, format(8));
    for (let i = 9; i < 15; i++) set(14 - i, 8, format(i));
    for (let i = 0; i < 8; i++) set(size - 1 - i, 8, format(i));
    for (let i = 8; i < 15; i++) set(8, size - 15 + i, format(i));
    set(8, size - 8, true);

    let cursor = 0, up = true;
    for (let right = size - 1; right > 0; right -= 2, up = !up) {
        if (right === 6) right--;
        for (let i = 0; i < size; i++) {
            const y = up ? size - 1 - i : i;
            for (let x = right; x >= right - 1; x--) {
                if (grid[y][x] !== null) continue;
                const bit = bits[cursor++] || 0;
                set(x, y, bit ^ ((x + y) % 2 === 0 ? 1 : 0));
            }
        }
    }
    const ctx = canvas.getContext("2d");
    ctx.fillStyle = "#fff";
    ctx.fillRect(0, 0, 185, 185);
    ctx.fillStyle = "#071313";
    grid.forEach((row, y) => row.forEach((black, x) => { if (black) ctx.fillRect((x + 4) * 5, (y + 4) * 5, 5, 5); }));
}
