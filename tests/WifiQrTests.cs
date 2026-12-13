using System;

public static partial class WifiQr
{
    public static void SelfTest()
    {
        if (Escape("a;b:c,\\\"") != "a\\;b\\:c\\,\\\\\\\"") throw new Exception("QR escaping");
        for (int version=2; version<=9; version++) {
            int count=Capacity[version];
            if (Encode(new string('x',count-2)).GetLength(0)!=version*4+17) throw new Exception("QR capacity");
            var data = new byte[count];
            for (int i=0; i<count; i++) data[i]=(byte)(i*13+5);
            byte[] encoded=Interleave(version,data);
            int blocks=version<6 ? 1 : 2;
            for (int b=0; b<blocks; b++)
                for (int i=0,root=1; i<Parity[version]; i++,root=Multiply(root,2)) {
                    int syndrome=0;
                    for (int j=b; j<encoded.Length; j+=blocks) syndrome=Multiply(syndrome,root)^encoded[j];
                    if (syndrome!=0) throw new Exception("QR parity");
                }
        }
        Create("测试热点","sample1234");
        Create(new string(';',32),new string('\\',63));
    }
}
