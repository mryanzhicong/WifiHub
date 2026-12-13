using System;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// QR Model 2, byte mode, error correction L. Versions 2 through 9 cover
// even a maximum-length Wi-Fi payload with every character escaped.
public static partial class WifiQr
{
    static readonly int[] Capacity = {0,0,34,55,80,108,136,156,194,232};
    static readonly int[] Parity = {0,0,10,15,20,26,18,20,24,30};

    static string Escape(string value)
    {
        var text = new StringBuilder();
        foreach (char c in value) {
            if ("\\;,:\"".IndexOf(c) >= 0) text.Append('\\');
            text.Append(c);
        }
        return text.ToString();
    }

    public static ImageSource Create(string ssid, string password, int quiet = 4)
    {
        string payload = "WIFI:T:WPA;S:" + Escape(ssid) + ";P:" + Escape(password) + ";;";
        bool[,] modules = Encode(payload);
        const int scale = 8;
        int n = modules.GetLength(0), side = (n + quiet*2) * scale;
        var pixels = new byte[side * side];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++) {
                int u = x/scale-quiet, v = y/scale-quiet;
                pixels[y*side+x] = (u>=0 && v>=0 && u<n && v<n && modules[u,v]) ? (byte)0 : (byte)255;
            }
        var bitmap = BitmapSource.Create(side, side, 96, 96, PixelFormats.Gray8, null, pixels, side);
        bitmap.Freeze();
        return bitmap;
    }

    static void Append(byte[] data, ref int cursor, int value, int length)
    {
        for (int i = length-1; i >= 0; i--, cursor++)
            data[cursor/8] |= (byte)(((value>>i)&1) << (7-cursor%8));
    }

    static bool[,] Encode(string payload)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        bool utf8 = bytes.Length != payload.Length;
        int version = 2, bits = 12 + bytes.Length*8 + (utf8 ? 12 : 0);
        while (version <= 9 && bits > Capacity[version]*8) version++;
        if (version > 9) throw new ArgumentException("热点名称及密码超出二维码长度限制。");
        byte[] data = new byte[Capacity[version]];
        int pos = 0;
        if (utf8) Append(data, ref pos, 0x71a, 12); // ECI 26 (UTF-8)
        Append(data, ref pos, 4, 4);
        Append(data, ref pos, bytes.Length, 8);
        foreach (byte b in bytes) Append(data, ref pos, b, 8);
        int padStart = (Math.Min(pos+4, data.Length*8)+7)/8;
        for (int i=padStart; i<data.Length; i++)
            data[i] = (i-padStart)%2 == 0 ? (byte)0xec : (byte)0x11;
        return new Symbol(version).Draw(Interleave(version, data));
    }

    static int Multiply(int a, int b)
    {
        int value = 0;
        while (b != 0) {
            if ((b&1)!=0) value ^= a;
            b >>= 1;
            a <<= 1;
            if (a > 255) a ^= 0x11d;
        }
        return value;
    }

    static byte[] Interleave(int version, byte[] data)
    {
        int blocks = version < 6 ? 1 : 2, size = data.Length/blocks, ecc = Parity[version];
        var generator = new int[ecc+1];
        generator[0] = 1;
        for (int i=0, root=1; i<ecc; i++, root=Multiply(root, 2))
            for (int j=i+1; j>0; j--) generator[j] ^= Multiply(generator[j-1], root);
        var result = new byte[(size+ecc)*blocks];
        for (int b=0; b<blocks; b++) {
            var work = new byte[size+ecc];
            Array.Copy(data, b*size, work, 0, size);
            for (int i=0; i<size; i++) {
                int lead = work[i];
                result[i*blocks+b] = data[b*size+i];
                for (int j=1; j<=ecc; j++) work[i+j] ^= (byte)Multiply(lead, generator[j]);
            }
            for (int i=size; i<work.Length; i++) result[i*blocks+b] = work[i];
        }
        return result;
    }

    sealed class Symbol
    {
        readonly int n;
        readonly bool[,] fixedCell, cells;

        void Set(int x, int y, bool dark)
        {
            if (x<0 || y<0 || x>=n || y>=n) return;
            cells[x,y] = dark;
            fixedCell[x,y] = true;
        }

        void Square(int x, int y, int radius)
        {
            for (int a=-radius; a<=radius; a++)
                for (int b=-radius; b<=radius; b++) {
                    int r = Math.Max(Math.Abs(a), Math.Abs(b));
                    Set(x+a, y+b, radius==4 ? (r==3 || r<2) : r!=1);
                }
        }

        static int Bch(int value, int shift, int polynomial)
        {
            int rest = value << shift;
            for (int i=5; i>=0; i--)
                if ((rest & (1<<(i+shift)))!=0) rest ^= polynomial << i;
            return (value << shift) | rest;
        }

        public Symbol(int version)
        {
            n = 17 + version*4;
            cells = new bool[n,n];
            fixedCell = new bool[n,n];
            for (int i=0; i<n; i++) {
                Set(6, i, i%2==0);
                Set(i, 6, i%2==0);
            }
            Square(3,3,4); Square(n-4,3,4); Square(3,n-4,4);
            int[] centers = version<7 ? new[]{6,n-7} : new[]{6,n/2,n-7};
            foreach (int x in centers)
                foreach (int y in centers)
                    if (!((x==6 && (y==6 || y==n-7)) || (x==n-7 && y==6)))
                        Square(x,y,2);
            if (version>=7) {
                int v = Bch(version,12,0x1f25);
                for (int i=0; i<18; i++) {
                    int a = n-11+i%3, b = i/3;
                    Set(a,b, ((v>>i)&1)!=0);
                    Set(b,a, cells[a,b]);
                }
            }
            Format(0);
        }

        void Format(int mask)
        {
            int bits = Bch(8|mask,10,0x537)^0x5412;
            for (int i=0; i<15; i++) {
                bool bit = (bits & (1<<i))!=0;
                if (i<8) Set(8, i<6 ? i : i+1, bit);
                else Set(i==8 ? 7 : 14-i, 8, bit);
                if (i<8) Set(n-1-i, 8, bit);
                else Set(8, n-15+i, bit);
            }
            Set(8,n-8,true);
        }

        static bool Mask(int k, int x, int y)
        {
            switch (k) {
                case 0: return (x+y)%2==0;
                case 1: return y%2==0;
                case 2: return x%3==0;
                case 3: return (x+y)%3==0;
                case 4: return (y/2+x/3)%2==0;
                case 5: return x*y%2+x*y%3==0;
                case 6: return (x*y%2+x*y%3)%2==0;
                default: return ((x+y)%2+x*y%3)%2==0;
            }
        }

        int Score()
        {
            int dark=0, penalty=0;
            for (int a=0; a<n; a++) {
                for (int dir=0; dir<2; dir++) {
                    int run=0, history=0;
                    for (int b=0; b<n; b++) {
                        bool bit = dir==0 ? cells[a,b] : cells[b,a];
                        run = ((history&1)!=0)==bit ? run+1 : 1;
                        history = ((history<<1) | (bit ? 1 : 0))&0x7ff;
                        if (run>=5) penalty += run==5 ? 3 : 1;
                        if (b>=10 && (history==0x5d0 || history==0x05d)) penalty+=40;
                        if (dir==0) {
                            if (bit) dark++;
                            if (a>0 && b>0 && cells[a-1,b]==bit && cells[a,b-1]==bit && cells[a-1,b-1]==bit)
                                penalty+=3;
                        }
                    }
                }
            }
            return penalty + 10*(Math.Abs(dark*20-10*n*n)/(n*n));
        }

        public bool[,] Draw(byte[] data)
        {
            int bestScore = int.MaxValue;
            bool[,] best = null;
            for (int mask=0; mask<8; mask++) {
                Format(mask);
                int pos=0;
                bool up=true;
                for (int right=n-1; right>0; right-=2) {
                    if (right==6) right--;
                    for (int row=0; row<n; row++) {
                        int y = up ? n-1-row : row;
                        for (int x=right; x>=right-1; x--) {
                            if (fixedCell[x,y]) continue;
                            bool bit = pos<data.Length*8 && ((data[pos/8]>>(7-pos%8))&1)!=0;
                            cells[x,y] = bit ^ Mask(mask,x,y);
                            pos++;
                        }
                    }
                    up=!up;
                }
                if (pos/8!=data.Length) throw new InvalidOperationException("二维码布局校验失败。");
                int score=Score();
                if (score<bestScore) {
                    best=(bool[,])cells.Clone();
                    bestScore=score;
                }
            }
            return best;
        }
    }
}
