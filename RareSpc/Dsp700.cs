namespace RareSpc
{
    internal class Dsp700
    {
        /// <summary>
        /// $0c: マスタ音量(左)
        /// </summary>
        public sbyte MasterVolumeL { get; set; }

        /// <summary>
        /// $1c: マスタ音量(右)
        /// </summary>
        public sbyte MasterVolumeR { get; set; }

        /// <summary>
        /// $2c: エコー音量(左)
        /// </summary>
        public sbyte EchoVolumeL { get; set; }

        /// <summary>
        /// $3c: エコー音量(右)
        /// </summary>
        public sbyte EchoVolumeR { get; set; }

        /// <summary>
        /// $4c: キーオンフラグ
        /// </summary>
        public byte KeyOn { get; set; }

        /// <summary>
        /// $5c: キーオフフラグ
        /// </summary>
        public byte KeyOff { get; set; }

        /// <summary>
        /// $6c: リセット・ミュート・エコー書き込みフラグとノイズクロック
        /// </summary>
        public byte Flags { get; set; }

        /// <summary>
        /// $7c: 音声とフラグ
        /// </summary>
        public byte Endx { get; set; }

        /// <summary>
        /// $0d: エコーフィードバック音量
        /// </summary>
        public sbyte Feedback { get; set; }

        /// <summary>
        /// $2d: ピッチモジュレーション有効
        /// </summary>
        public byte PitchModOn { get; set; }

        /// <summary>
        /// $3d: ノイズ有効
        /// </summary>
        public byte NoiseOn { get; set; }

        /// <summary>
        /// $4d: エコー有効
        /// </summary>
        public byte EchoOn { get; set; }

        /// <summary>
        /// $5d: サンプルテーブルアドレス
        /// </summary>
        public byte Dir { get; set; }

        /// <summary>
        /// $6d: エコー用リングバッファアドレス
        /// </summary>
        public byte EchoBufAddr { get; set; }

        /// <summary>
        /// $7d: エコーディレイ
        /// </summary>

        public byte EchoDelay { get; set; }

        /// <summary>
        /// $xf: FIRフィルタ係数
        /// </summary>
        public long Fir { get; set; }

        /// <summary>
        /// 音声チャンネルのパラメータ
        /// </summary>
        public Voice[] Voices { get; } = [new(), new(), new(), new(), new(), new(), new(), new()];

        public class Voice
        {
            /// <summary>
            /// $x0: 音量(左)
            /// </summary>
            public sbyte VolumeL { get; set; }  // $x0

            /// <summary>
            /// $x1: 音量(右)
            /// </summary>
            public sbyte VolumeR { get; set; }  // $x1

            /// <summary>
            /// $x2-$x3: ピッチ
            /// </summary>
            public ushort Pitch { get; set; }   // $x2-$x3

            /// <summary>
            /// $x4: サンプル番号
            /// </summary>
            public byte Srcn { get; set; }      // $x4

            /// <summary>
            /// $x5-$x6: ADSR
            /// </summary>
            public ushort Adsr { get; set; }    // $x5-$x6

            /// <summary>
            /// $x7: ゲイン設定
            /// </summary>
            public byte Gain { get; set; }      // $x7

            /// <summary>
            /// $x8: エンベロープ値
            /// </summary>
            public byte Envx { get; set; }      // $x8

            /// <summary>
            /// $x9: 現在の波高値
            /// </summary>
            public sbyte OutxL { get; set; }    // $x9
        }
    }
}