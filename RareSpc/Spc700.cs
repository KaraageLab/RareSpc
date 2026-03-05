namespace RareSpc
{
    internal class Spc700
    {
        /// <summary>
        /// $f0: テスト機能
        /// </summary>
        public byte Test { get; set; }

        /// <summary>
        /// $f1: I/Oとタイマーの調整
        /// </summary>
        public byte Control { get; set; }

        /// <summary>
        /// $f4: CPU I/Oポート0
        /// </summary>
        public byte CpuIO0 { get; set; }

        /// <summary>
        /// $f5: CPU I/Oポート1
        /// </summary>
        public byte CpuIO1 { get; set; }

        /// <summary>
        /// $f6: CPU I/Oポート2
        /// </summary>
        public byte CpuIO2 { get; set; }

        /// <summary>
        /// $f7: CPU I/Oポート3
        /// </summary>
        public byte CpuIO3 { get; set; }

        /// <summary>
        /// $fa: タイマー0スケーリングターゲット
        /// </summary>
        public byte T0Target { get; set; }

        /// <summary>
        /// $fb: タイマー1スケーリングターゲット
        /// </summary>
        public byte T1Target { get; set; }

        /// <summary>
        /// $fc: タイマー2スケーリングターゲット
        /// </summary>
        public byte T2Target { get; set; }

        /// <summary>
        /// $fd: タイマー0出力
        /// </summary>
        public byte T0Out { get; set; }

        /// <summary>
        /// $fe: タイマー1出力
        /// </summary>
        public byte T1Out { get; set; }

        /// <summary>
        /// $ff: タイマー2出力
        /// </summary>
        public byte T2Out { get; set; }
    }
}