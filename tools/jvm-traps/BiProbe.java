import java.math.BigInteger;
public class BiProbe {
    static String hex(byte[] b, int n) {
        StringBuilder s = new StringBuilder();
        for (int i = 0; i < n && i < b.length; i++) s.append(String.format("%02x", b[i]));
        return s.toString();
    }
    public static void main(String[] a) {
        // 情形 1：最高位为 1（约 1/2 的会话会命中）
        byte[] raw = new byte[384];
        raw[0] = (byte) 0xFF;
        for (int i = 1; i < 384; i++) raw[i] = 0x11;
        BigInteger u = new BigInteger(1, raw);
        byte[] rt = u.toByteArray();
        System.out.println("[1] 最高位=1: BigInteger(1,raw).toByteArray().length = " + rt.length
                + " (原始 384)  多出的前缀 = " + hex(rt, 2));
        System.out.println("    new BigInteger(raw) 被解释成负数? " + (new BigInteger(raw).signum() < 0));

        // 情形 2：带前导零（约 1/256 的会话会命中 —— 真机 300 轮压测里命中过 2 次）
        byte[] lead = new byte[384];
        for (int i = 2; i < 384; i++) lead[i] = 0x22;
        BigInteger v = new BigInteger(1, lead);
        System.out.println("[2] 带 2 字节前导零: toByteArray().length = " + v.toByteArray().length
                + " (原始 384) -> 前导零被吃掉");

        // 情形 3：Kotlin/Java 里 ByteArray 是有符号的
        byte b = (byte) 0xD2;
        System.out.println("[3] (byte)0xD2 直接比较 == 0x52 ? " + (b == 0x52)
                + "   ; (b & 0x7F) == 0x52 ? " + ((b & 0x7F) == 0x52)
                + "   ; b.toInt() = " + (int) b + " (不是 210)");

        // 情形 4：没有无符号 long —— ntp2ts 的 (ntp>>16)*44100 溢出
        long ntp = 0xE8A1B2C3D4E5F600L;      // 典型 NTP 时间戳，最高位为 1
        long naive = (ntp >> 16) * 44100L;    // 算术右移 + 溢出
        BigInteger safe = BigInteger.valueOf(ntp).and(new BigInteger("FFFFFFFFFFFFFFFF", 16))
                .shiftRight(16).multiply(BigInteger.valueOf(44100));
        System.out.println("[4] long 直算 = " + naive + "  (负数/已溢出)");
        System.out.println("    BigInteger 正确值 = " + safe);
        System.out.println("    Kotlin ULong 也行: " + java.lang.Long.toUnsignedString(ntp >>> 16));
    }
}
