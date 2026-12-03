namespace RareSpc
{
    internal unsafe class DkqDriver
    {
        private const int LogicalVoiceCount = 16;   // 論理的なチャンネル数(BGM 8ch + SFX 8ch)
        private const int PhysicalVoiceCount = 8;   // 物理的なチャンネル数(DCP700 8ch)
        private const int SequenceEntry = 0x1300;
        private const int SfxEntry = 0x2410;
        private const int ExtraSfxEntry = 0x2e94;

        private static readonly ushort[] PitchTable = [0x0000,
            // C    C#/Db   D       D#/Eb   E       F       F#/Gb   G       G#/Ab   A       A#/Bb   B   
            0x0040, 0x0044, 0x0048, 0x004c, 0x0051, 0x0055, 0x005b, 0x0060, 0x0066, 0x006c, 0x0072, 0x0079, // oct.0
            0x0080, 0x0088, 0x0090, 0x0098, 0x00a1, 0x00ab, 0x00b5, 0x00c0, 0x00cb, 0x00d7, 0x00e4, 0x00f2, // oct.1
            0x0100, 0x010f, 0x011f, 0x0130, 0x0143, 0x0156, 0x016a, 0x0180, 0x0196, 0x01af, 0x01c8, 0x01e3, // oct.2
            0x0200, 0x021e, 0x023f, 0x0261, 0x0285, 0x02ab, 0x02d4, 0x02ff, 0x032d, 0x035d, 0x0390, 0x03c7, // oct.3
            0x0400, 0x043d, 0x047d, 0x04c2, 0x050a, 0x0557, 0x05a8, 0x05fe, 0x065a, 0x06ba, 0x0721, 0x078d, // oct.4
            0x0800, 0x087a, 0x08fb, 0x0984, 0x0a14, 0x0aae, 0x0b50, 0x0bfd, 0x0cb3, 0x0d74, 0x0e41, 0x0f1a, // oct.5
            0x1000, 0x10f4, 0x11f6, 0x1307, 0x1429, 0x155c, 0x16a1, 0x17f9, 0x1966, 0x1ae9, 0x1c82, 0x1e34, // oct.6
            0x2000, 0x21e7, 0x23eb, 0x260e, 0x2851, 0x2ab7, 0x2d41, 0x2ff2, 0x32cc, 0x35d1, 0x3904, 0x3c68, // oct.7
            0x3fff];    // $1199

        private readonly Spc700 spc = new();
        private readonly Dsp700 dsp = new();
        private readonly VoiceParams[] voices = new VoiceParams[LogicalVoiceCount];
        private byte* sequenceData;
        private byte* sfxData;
        private byte* extraSfxData;
        private byte val_0a;        // $0a (not used?)
        private bool driverActive;  // $1c
        private bool isMonaural;     // $1d
        private short tempoAccm;    // $1e, $20(carry)
        private byte tempo;         // $1f
        private short sfxTempoAccm; // $21, $23(carry)
        private byte sfxTempo;      // $22
        private byte t0target;      // $e4
        private byte* trackAddr;    // $e5(L), $e6(H)
        private byte val_e7;        // $e7 (not used?)
        private byte val_e8;        // $e8 (not used?)
        private byte lastCommand;   // $e9
        private short remainingWords;   // $ea(L), $eb(H)
        private short sfx5PitchShift;       // $ec(L), $ed(H)
        private short sfx5PrevPitchShift;   // $ee(L), $ef(H)
        private sbyte mvolL;        // $230
        private sbyte mvolR;        // $231
        private sbyte evolL;        // $232
        private sbyte evolR;        // $233
        private byte noiseClock;    // $4b4
        private byte dspFlags;      // $4b5
        private sbyte mvolScale;    // $4b6 (マスタ音量の倍率(%))
        private byte echoBuffer;    // $4b7 (DSPのESAと同じ値)
        private (sbyte l, sbyte r) volPreset1;  // $4b8
        private (sbyte l, sbyte r) volPreset2;  // $4ba
        private ushort targetAddress;   // $539, $542
        private byte commandParam;  // $055d
        private readonly byte[] SrcnTable = new byte[256];  // $560

        public DkqDriver()
        {
            for (int i = 0; i < LogicalVoiceCount; i++)
                voices[i] = new VoiceParams() { ID = i };
        }

        /// <summary>
        /// $4d8: データローダー
        /// </summary>
        public void Upload()
        {
            // $4d8 システム初期化
            spc.CpuIO0 = 0;     // $4dd
            lastCommand = 1;    // $4df

            // $4e6 $d000-$ffffをゼロクリア

            lastCommand = spc.CpuIO0;
            spc.CpuIO0 = lastCommand;

            // $4f3 DSP初期化
            dsp.Flags = 0xff;       // $4f5
            dsp.EchoDelay = 0;      // $4fa
            dsp.EchoBufAddr = 0xff; // $500
            echoBuffer = 0xff;      // $505

            // データ受信
            byte sync = lastCommand;    // $508

            while (true)
            {
                if (spc.CpuIO0 != sync) { }  // $50a
                // $538: mov $0672+y, a; $541: mov $0672+y, a; のオペランドを書き換え(自己書き換えコード)
                targetAddress = (ushort)(spc.CpuIO1 | (spc.CpuIO2 << 8));   // $50e
                spc.CpuIO0 = sync;  // $510
                sync++;             // $512

                if (spc.CpuIO0 != sync) { } // $51f

                remainingWords = (short)(spc.CpuIO1 | (spc.CpuIO2 << 8));  // $523
                spc.CpuIO0 = sync;  // $525
                sync++;             // $527

                if (--remainingWords < 0) break;    // $52e

                // データ本体の受信
                int ofs = 0;    // $530
                while (true)
                {
                    // 同期待機
                    while (spc.CpuIO0 != sync) { }  // $532

                    // $536: データ転送
                    // ram[(ushort)(targetAddress + ofs++)] = spc.CpuIO0;   // $536
                    // ram[(ushort)(targetAddress + ofs++)] = spc.CpuIO1;   // $540

                    spc.CpuIO0 = sync;  // $53d
                    sync++;

                    // $545->$54e: ofsのオーバーフローチェック
                    // ofs = 0 なら targetAddress を 256 増やしてページ切り替え
                    // このコードでは ofs を int で持っているので不要

                    if (--remainingWords < 0) break;    // $547
                }
            }

            lastCommand = sync; // $556
            Boot(true);         // $55a: jmp ($0539+x) (最後に送られてきたtargetAddressへ処理を継続)
        }

        /// <summary>
        /// $4d8: データローダー
        /// </summary>
        public void Play(byte* sequenceData, byte* sfxData, byte* extraSfxData) 
        {
            this.sequenceData = sequenceData;
            this.sfxData = sfxData;
            this.extraSfxData = extraSfxData;
            Boot(true);     // $55a: jmp ($0539+x) (最後に送られてきたtargetAddressへ処理を継続)
        }

        /// <summary>
        /// $660, $672: SPC700初期化
        /// </summary>
        public void Boot(bool isFirstTime)
        {
            trackAddr = isFirstTime ?
                sequenceData :  // $672
                sequenceData + ((ushort*)(sequenceData + 0x12))[commandParam] - SequenceEntry;  // $660

            Init();             // $678

            driverActive = false;   // $67b
            isMonaural = false;      // $67f
            spc.Control = 0;        // $681
            MainLoop();
        }

        /// <summary>
        /// $683: メインループ
        /// </summary>
        private void MainLoop()
        {
            while (true)
            {
                // コマンド同期
                byte current = spc.CpuIO0;      // $683
                if (current == lastCommand)     // $685
                {
                    commandParam = spc.CpuIO2;  // $68c
                    byte cmd = spc.CpuIO1;      // $691
                    spc.CpuIO0 = current;       // $693
                    lastCommand++;              // $695

                    if (cmd < 0x80)             // $699
                    {
                        // $773
                        PlaySfx(cmd, commandParam); // $776
                        goto label_78e;                 // $779
                    }
                    else
                    {
                        // $6a0
                        switch (cmd & 0x7)      // $6a4: jmp ($06a7+x)
                        {
                            case 0:
                                val_e8 = commandParam;  // $70a
                                break;  // -> $781

                            case 1:
                                val_e7 = commandParam;  // $702
                                break;  // -> $781

                            case 2: // $6fa
                                isMonaural = commandParam != 0;  // $6fa
                                break;  // -> $781

                            case 3:
                                // 現在のトラックを停止し、commandParam で指定されたトラックを再生
                                FadeOut();  // $6b7
                                goto playback;

                            case 4:
                                sfx5PitchShift = (sbyte)commandParam;   // $739
                                sfx5PitchShift <<= 3;                   // $756
                                dsp.EchoOn &= 0xdf;                     // $768
                                break;

                            case 5:
                                sbyte s = mvolScale;                // $712
                                mvolScale = (sbyte)commandParam;    // $719
                                VoiceParams voice = voices[5];      // $717
                                voice.VolumeL = ScaleVolume(voice.VolumeL);   // $71f
                                voice.VolumeR = ScaleVolume(voice.VolumeR);   // $729
                                mvolScale = s;  // $733
                                break;  // -> $781

                            case 6:
                                driverActive = true;    // $77b
                                spc.Control = 0;        // $77e
                                break; // -> $781

                            case 7:
                                if (commandParam == 0)  // $7db
                                    StopAll();  // $7e3
                                return;
                        }

                    }
                }

                if (driverActive) continue; // $781

                spc.T0Target = t0target;    // $788
                spc.Control = 1;            // $78b (T0有効)

            label_78e:
                while (spc.T0Out == 0) { }  // $78e

                spc.Control = 1;            // $792
                Update();                   // $795
            }

        playback:
            Boot(false);    // $6e8: jmp $660
        }

        /// <summary>
        /// $6b7: 全チャンネルフェードアウト
        /// </summary>
        private void FadeOut()
        {
            for (int i = 127; i > 0; i--)   // $6b7
            {
                for (int v = 0; v < PhysicalVoiceCount; v++) // $6b9
                {
                    dsp.Voices[i].VolumeR = decrease(dsp.Voices[i].VolumeR);    // $6bc
                    dsp.Voices[i].VolumeL = decrease(dsp.Voices[i].VolumeL);    // $6c1
                }

                dsp.MasterVolumeL = decrease(dsp.MasterVolumeL);    // $6cd
                dsp.MasterVolumeR = decrease(dsp.MasterVolumeR);    // $6d3
                dsp.EchoVolumeL = decrease(dsp.EchoVolumeL);        // $6d9
                dsp.EchoVolumeR = decrease(dsp.EchoVolumeR);        // $6dc
            }

            static sbyte decrease(sbyte val) =>
                val == 0        // $6ed
                ? (sbyte)0      // $6f7
                : val > 0       // $6ef
                ? (sbyte)(val - 2)  // $6f1
                : (sbyte)(val + 2); // $6f5
        }

        /// <summary>
        /// $795: ティック更新
        /// </summary>
        private void Update()
        {
            // テンポ加算器は実際には8ビットで、キャリーフラグをror命令で$28ないし$2bに格納する                            
            tempoAccm &= 0xff;          // $795: mov $20, #$0 (キャリークリア)
            tempoAccm += tempo;         // $798
            sfxTempoAccm &= 0xff;       // $79e: mov $23, #$0 (キャリークリア)
            sfxTempoAccm += sfxTempo;   // $7a1

            for (int i = 0; i < PhysicalVoiceCount; i++)    // $7a7
            {
                if (tempoAccm < 0x100)  // $7a9
                    ProcLfo(voices[i]); // $7ad
                else
                {
                    while (ProcSequence(voices[i]) != 0) { } // $7b2
                }

                // $7b7
                if (voices[i].IsSfxActive)      // $7b7
                {
                    if (sfxTempoAccm < 0x100)   // $7c1
                        ProcLfo(voices[i + 8]); // $7c5
                    else
                    {
                        while (ProcSequence(voices[i + 8]) != 0) { } // $7ca
                    }
                }
            }
        }

        /// <summary>
        /// $7e3: 再生停止
        /// </summary>
        private void StopAll()
        {
            dsp.KeyOff = 0xff;      // $7e3
            spc.Control = 0;        // $7e9
            spc.T1Target = 0xc8;    // $7ec
            spc.Control = 2;        // $7ef (T1有効)

            while (spc.T1Out == 0) { }  // $7f2

            dsp.Flags = 0xa0;       // $7f6
            dsp.EchoOn = 0;         // $7fc
            dsp.EchoVolumeL = 0;    // $803
            dsp.EchoVolumeR = 0;    // $808

            Init();                 // $80d
        }

        /// <summary>
        /// $813: シーケンスインタプリタ
        /// </summary>
        private int ProcSequence(VoiceParams voice)
        {
            if (!voice.IsActive)  // $813
                return 0;   // $818

            // 実際のドライバはノートイベントの長さを上位バイトと下位バイトに分けて管理している
            // 下位8ビットをデクリメントした後、その値と上位バイトの値で処理を割り振っているが、
            // その内容は上位バイトへの繰り下がりの処理を正しく扱うだけのコード。
            voice.Duration--;       // $81b
            switch (voice.Duration)
            {
                case 0:     // $82f
                    // $833
                    return ProcSeqCmd(voice);   // $850

                case 1:     // $81f
                    // $839
                    if (voice.IsSfxActive)  // $83d
                        break;  // $840
                    dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $842
                    break;

                case unchecked((ushort)-1):     // $823
                    // $827
                    // オーバーフローした時(基本しない)用のコード
                    // 実際のドライバでは8ビット管理なので、16ビットの長さを使う場合は上位バイトの繰り下げ処理を行う
                    return ProcSeqCmd(voice);   // $829
            }

            // $84a
            ProcLfo(voice);
            return 0;   // $84d

        }

        /// <summary>
        /// $850: シーケンスコマンド処理
        /// </summary>
        private int ProcSeqCmd(VoiceParams voice) 
        {
            sbyte cmd = (sbyte)*voice.SequencePtr;   // $850
            if (cmd >= 0)   // $858
            {
                // 0x00-0x7f: コマンドイベント
                // $85c
                return cmd switch   // $85f: jmp ($0fa5+x)
                {
                    0x00 => EndOfTrack(voice),
                    0x01 => SetInstrument(voice),
                    0x02 => SetVolume(voice),
                    0x03 => Jump(voice),
                    0x04 => Call(voice),
                    0x05 => Return(voice),
                    0x06 => EnableDefaultDuration(voice),
                    0x07 => DisableDefaultDuration(voice),
                    0x08 => EnablePitchBendUp(voice),
                    0x09 => EnablePitchBendDown(voice),
                    0x0a => DisablePitchBend(voice),
                    0x0b => SetTempo(voice),
                    0x0c => AddTempo(voice),
                    0x0d => EnablePitchLfo(voice),
                    0x0e => DisablePitchLfo(voice),
                    0x0f => EnablePitchLfoWithDelay(voice),
                    0x10 => SetAdsr(voice),
                    0x12 => Detune(voice),
                    0x13 => Transpose(voice),
                    0x14 => TransposeRelative(voice),
                    0x15 => SetEchoParams(voice),
                    0x16 => EchoOn(voice),
                    0x17 => EchoOff(voice),
                    0x18 => SetFir(voice),
                    0x19 => SetNoiseClock(voice),
                    0x1a => NoiseOn(voice),
                    0x1b => NoiseOff(voice),
                    0x1c => SetDefaultNote1(voice),
                    0x1d => SetDefaultNote2(voice),
                    0x1e => SetPreset(voice),
                    0x1f => SetEchoDelay(voice),
                    0x20 => LoadPreset1(voice),
                    0x21 => CallOnce(voice),
                    0x22 => SetVoiceParams(voice),
                    0x23 => SetMonoVolume(voice),
                    0x24 => SetMVolScale(voice),
                    0x26 => EnableSimplePitchBendDown(voice),
                    0x27 => EnableSimplePitchBendUp(voice),
                    0x2b => EnableLongDuration(voice),
                    0x2c => DisableLongDuration(voice),
                    0x30 => EchoOff(voice),
                    0x31 => LoadPreset2(voice),
                    0x32 => EchoOff(voice),
                    _ => 1,
                };
            }
            else
            {
                // 0x80-0xff: ノートイベント
                ProcNote(voice, (byte)cmd); // $862
                return 0;       // $865
            }
        }

        /// <summary>
        ///  $867: ノートイベント
        /// </summary>
        private void ProcNote(VoiceParams voice, byte note)
        {
            if (note == 0x80)   // $867
            {
                // 休符
                if (!voice.IsSfxActive)  // $86b
                {
                    dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $870
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = 0;            // $878
                }
            }
            else
            {
                // 音符
                int noteNo;
                if (note < 0xe0) // $88b
                    noteNo = note;
                else if (note == 0xe1) //$88f
                    noteNo = voice.DefaultNote2;    // $897
                else noteNo = voice.DefaultNote1;   // $893

                // DKC互換; 3オクターブのトランスポーズが補正で入る。
                // DKCの0x81とDKC2/3の0x81は同じピッチとなる。
                // oct0-2を使用する場合は、トランスポーズを設定するときに予め36引いておく。
                noteNo += voice.Transpose + 36;     // $899, $89c
                noteNo &= 0x7f;
                int pitch = PitchTable[noteNo];         // 8df
                if (voice.Tuning != 0)  // $8a1
                {
                    // $8a5 - $8dd
                    int delta = (byte)((pitch * Math.Abs((int)voice.Tuning)) >> 10);
                    pitch += voice.Tuning < 0 ? -delta : delta;
                }

                // $8ea
                if (!voice.IsSfxActive) // $8f1
                {
                    dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeL = ScaleVolume(voice.VolumeL);   // $8f9
                    dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeR = ScaleVolume(voice.VolumeR);   // $901

                    if (voice.EffectFlags.GetFlag(0))   // $90d
                    {
                        voice.PitchBendDelayCounter = voice.PitchBendDelay;             // $914
                        voice.PitchBendCurrentTimeDelta = voice.PitchBendTimeDelta;     // $91a
                        voice.PitchBendTotalCounter = voice.PitchBendTotalCount;        // $920
                        voice.PitchBendPreBendCounter = voice.PitchBendPreBendCount;    // $925
                    }

                    if (voice.EffectFlags.GetFlag(1))   // $92b
                    {
                        voice.PitchLfoDepth = (sbyte)Math.Abs((int)voice.PitchLfoDepth);// $932
                        voice.PitchLfoCounter = (byte)(voice.PitchLfoLength >> 1);      // $93d
                        voice.PitchLfoDeltaTimeCounter = voice.PitchLfoRate;            // $943
                        voice.PitchLfoDelayCounter = voice.PitchLfoDelay;               // $948
                    }

                    // キーオン
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch = (ushort)pitch;  // $94d
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Srcn = voice.Instrument;              // $95b
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Adsr = voice.Adsr;                    // $962
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Gain = 0x7f;                          // $970
                    dsp.KeyOff = 0;                                                                 // $975
                    dsp.KeyOn = (byte)(1 << (voice.ID % PhysicalVoiceCount));                       // $97b
                }
            }

            // $983
            if ((byte)voice.DefaultDuration != 0)   // 固定デュレーションが256の倍数だと固定デュレーション無効として扱われる(元実装のバグ)
            {
                voice.Duration = voice.DefaultDuration; // $98b
                // $995: bra $9ae
                voice.SequencePtr++;     // $9ae
            }
            else
            {
                // 997
                voice.SequencePtr++;
                if (voice.UseLongDuration)  // $99d
                {
                    voice.Duration = (ushort)((voice.SequencePtr[0] << 8) | voice.SequencePtr[1]);    // $997, $9a7 (Big Endian!!)
                    voice.SequencePtr += 2;  // $9ab
                }
                else
                {
                    voice.Duration = voice.SequencePtr[0];    // $997
                    voice.SequencePtr++;     // $9ab
                }
            }
        }

        /// <summary>
        /// $9bc: LFO・ピッチベンド処理
        /// </summary>
        private void ProcLfo(VoiceParams voice)
        {
            if (voice.EffectFlags.GetFlag(0))
                ProcPitchBend(voice);

            // $a39
            if (voice.EffectFlags.GetFlag(1))
                ProcPitchLfo(voice);

            // $ab4
            // 機能自体は残っているうえに強化されているが、アクセスする手段はない。
            if ((voice.EffectFlags & 0xc) != 0)
                ProcVolumeLfo(voice);
        }

        /// <summary>
        /// $9c6: ピッチベンド処理
        /// </summary>
        private void ProcPitchBend(VoiceParams voice)
        {
            if (voice.PitchBendDelayCounter != 0)   // $9c6
            {
                if (voice.PitchBendDelayCounter == 0xff) return;   // $9cd: beq $0a39
                voice.PitchBendDelayCounter--;     // $9cf
                if (voice.PitchBendDelayCounter != 0) return;      // $9d3: bne $0a39

                // ピッチベンド開始
                voice.PitchBendCurrentTimeDelta = 1;    // $9d5
            }

            // $9da
            if (--voice.PitchBendCurrentTimeDelta != 0) return; // $9e1: bne $0a39

            voice.PitchBendCurrentTimeDelta = voice.PitchBendTimeDelta; // $9e3
            if (voice.PitchBendPreBendCounter != 0)     // $9c9
            {
                voice.PitchBendPreBendCounter--;    // $9ee
                // デルタを符号反転して加算、つまりデルタを引く
                voice.Pitch = (ushort)(voice.Pitch - voice.PitchBendDelta);     // $9ef
            }
            else voice.Pitch = (ushort)(voice.Pitch + voice.PitchBendDelta);    // $a10

            if (!voice.IsSfxActive) // $a1b
                dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch;  // $a20
            voice.PitchBendTotalCounter--;                  // $a30
            if (voice.PitchBendTotalCounter != 0) return;   // $a32: bne $0a39
            voice.PitchBendDelayCounter = 0xff;             // $a34
        }

        /// <summary>
        /// $a40: ピッチLFO(ビブラート)処理
        /// </summary>
        private void ProcPitchLfo(VoiceParams voice)
        {
            if (voice.PitchLfoDelayCounter != 0)    // $a40
            {
                voice.PitchLfoDelayCounter--;       // $a44
                return; // $a46: bra $0ab4
            }

            voice.PitchLfoDeltaTimeCounter--;       // $a48
            if (voice.PitchLfoDeltaTimeCounter != 0) return;            // $a4a: bne $0ab4
            voice.PitchLfoDeltaTimeCounter = voice.PitchLfoRate;        // $a4c
            ushort pitch = voice.Pitch;

            if (voice.ID == 13)             // $a64
            {
                if (sfx5PitchShift != sfx5PrevPitchShift)       // $a69, $a6f                 
                {
                    pitch = (ushort)(pitch - sfx5PrevPitchShift + sfx5PitchShift);  // $a79
                    sfx5PrevPitchShift = sfx5PitchShift;        // $a7e
                }
            }

            voice.Pitch = (ushort)(pitch + voice.PitchLfoDepth);    // $a87

            if (!voice.IsSfxActive)     // $a8d
                dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch;  // $a92

            voice.PitchLfoCounter--;    // $aa2
            if (voice.PitchLfoCounter != 0) return;             // $aa4: bne $0ab4
            voice.PitchLfoCounter = voice.PitchLfoLength;       // $aa6
            voice.PitchLfoDepth = (sbyte)-voice.PitchLfoDepth;  // $aab
        }

        /// <summary>
        /// $abe: ボリュームLFO(トレモロ)処理
        /// </summary>
        private void ProcVolumeLfo(VoiceParams voice) 
        {
            if (voice.VolumeLfoDelayCounter != 0)   // $abe
            {
                voice.VolumeLfoDelayCounter--;      // $ac3
                return; // $aca: jmp $0b17 -> ret
            }

            // $acd
            voice.VolumeLfoDeltaTimeCounter--;
            if (voice.VolumeLfoDeltaTimeCounter != 0) return;       // $ad6: jmp $0b17 -> ret
            voice.VolumeLfoDeltaTimeCounter = voice.VolumeLfoRate;  // $ad9

            if (!voice.IsSfxActive)  // $adf
            {
                // 機能自体がDKC時代のドライバの残骸なのでボリュームスケーリングが行われていない
                dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeL = voice.VolumeL;  // $ae4
                dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeR = voice.VolumeR;  // $af4
            }

            voice.VolumeLfoCounter--;    // $af8
            if (voice.VolumeLfoCounter != 0) return;    // $aff: bne $0b17 -> ret
            if (voice.EffectFlags.GetFlag(3)) return;       // $b06: bne $0b17 -> ret
            voice.VolumeLfoCounter = voice.VolumeLfoLength;         // $b08
            voice.VolumeLfoDepth = (sbyte)-voice.VolumeLfoDepth;    // $b0e
        }

        /// <summary>
        /// $b18: vcmd 0 - チャンネル停止
        /// </summary>
        private int EndOfTrack(VoiceParams voice)
        {
            voice.IsActive = false;     // $b19
            if (!voice.IsSfxActive)     // $b1b
                dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $b23

            if (voice.ID >= PhysicalVoiceCount) // $b2b
            {
                int id = voice.ID - 8;              // $b31
                voices[id].IsSfxActive = false;     // $b35
                dsp.NoiseOn = dsp.NoiseOn.ClearFlag(id);    // $b3a
                dsp.EchoOn = voices[id].EchoOn           // $b49
                    ? dsp.EchoOn.SetFlag(id)        // $b4e
                    : dsp.EchoOn.ClearFlag(id);     // $b57
            }

            return 0;   // $b61
        }

        /// <summary>
        /// $b72: vcmd 1 - プログラムチェンジ
        /// </summary>
        private int SetInstrument(VoiceParams voice)
        {
            voice.Duration = 1; // $b72
            voice.SequencePtr++;
            voice.Instrument = SrcnTable[*voice.SequencePtr];    // $b75
            voice.SequencePtr++; // $b78
            return 1;           // $b88
        }

        /// <summary>
        /// $b97: vcmd 22 - プログラムチェンジ他一括設定
        /// </summary>
        private int SetVoiceParams(VoiceParams voice) 
        {
            voice.Duration = 1; // $b97
            voice.SequencePtr++;
            voice.Instrument = *voice.SequencePtr;   // $b9a
            voice.SequencePtr++;
            voice.Transpose = (sbyte)*voice.SequencePtr; // $b9d
            voice.SequencePtr++;
            voice.Tuning = (sbyte)*voice.SequencePtr;    // $ba3
            voice.SequencePtr++;
            ApplyVoiceVolume(voice);      // $ba8
            voice.SequencePtr--;
            SetAdsr(voice);     // $bac
            return 1;
        }

        /// <summary>
        /// $bb6: vcmd 2 - チャンネル音量設定
        /// </summary>
        private int SetVolume(VoiceParams voice)
        {
            voice.Duration = 1; // $bb6
            voice.SequencePtr++;
            ApplyVoiceVolume(voice);      // $bc2
            return 1;           // $bbf
        }

        /// <summary>
        /// $bc2: チャンネル音量設定(本体)
        /// </summary>
        private void ApplyVoiceVolume(VoiceParams voice) 
        {
            if (isMonaural)      // $bc2
            {
                sbyte volume = (sbyte)(((sbyte)voice.SequencePtr[0] + (sbyte)voice.SequencePtr[1]) >> 1); // $bd2
                voice.VolumeL = voice.VolumeR = volume;     // $be9
            }
            else
            {
                voice.VolumeL = (sbyte)voice.SequencePtr[0]; // $bc6
                voice.VolumeR = (sbyte)voice.SequencePtr[1]; // $bc8
            }

            // 実際には各コマンド処理コードの末尾で計算している
            voice.SequencePtr += 2;
        }

        /// <summary>
        /// $bf0: vcmd 23 - チャンネル音量設定(モノラル)
        /// </summary>
        private int SetMonoVolume(VoiceParams voice) 
        {
            voice.Duration = 1; // $bf0
            voice.SequencePtr++;
            voice.VolumeL = voice.VolumeR = (sbyte)*voice.SequencePtr;   // $bf6
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $c02: vcmd 20 - 音量プリセット1
        /// </summary>
        private int LoadPreset1(VoiceParams voice) 
        {
            voice.Duration = 1;     // $0c02
            voice.VolumeL = volPreset1.l;   // $c05
            voice.VolumeR = volPreset1.r;   // $c0b
            if (isMonaural)  // $c11
                voice.VolumeL = voice.VolumeR = (sbyte)((voice.VolumeL + voice.VolumeR) / 2);   // $c2e
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $c18: vcmd 31 - 音量プリセット2
        /// </summary>
        private int LoadPreset2(VoiceParams voice)
        {
            voice.Duration = 1;     // $0c18
            voice.VolumeL = volPreset2.l;   // $c1b
            voice.VolumeR = volPreset2.r;   // $c21
            if (isMonaural)  // $c29
                voice.VolumeL = voice.VolumeR = (sbyte)((voice.VolumeL + voice.VolumeR) / 2);   // $c2e
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $c4e: vcmd 24 - マスタ音量倍率設定
        /// </summary>
        private int SetMVolScale(VoiceParams voice)
        {
            voice.Duration = 1;     // $c4e
            voice.SequencePtr++;
            mvolScale = (sbyte)*voice.SequencePtr;   // $c53
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $c59: 音量スケーリング
        /// </summary>
        private sbyte ScaleVolume(sbyte vol) => (sbyte)int.Clamp(vol * mvolScale / 100, -128, 127);

        /// <summary>
        /// $c83: vcmd 1e - 音量プリセット登録
        /// </summary>
        private int SetPreset(VoiceParams voice) 
        {
            voice.Duration = 1; // $c83
            voice.SequencePtr++;
            volPreset1 = ((sbyte)voice.SequencePtr[0], (sbyte)voice.SequencePtr[1]);  // $c86
            volPreset2 = ((sbyte)voice.SequencePtr[2], (sbyte)voice.SequencePtr[3]);  // $c92
            voice.SequencePtr += 4;
            return 1;
        }

        /// <summary>
        /// $ca0: vcmd 1f - エコーディレイ設定
        /// </summary>
        private int SetEchoDelay(VoiceParams voice) 
        {
            voice.Duration = 1; // $ca0
            voice.SequencePtr++;
            dsp.Flags = 0x20;   // $10f0 (エコー禁止)
            byte edl = *voice.SequencePtr;       // $ca3
            dsp.EchoDelay = (byte)(edl >> 1);   // $ca8
            edl <<= 2;                          // $cb2
            edl = (byte)(0xff - edl);           // $cb7
            dsp.EchoBufAddr = echoBuffer = edl; // $cbc

            // $cc1: エコー用リングバッファのゼロクリア

            voice.SequencePtr++; // $cd4
            return 1;
        }

        /// <summary>
        /// $cd7: vcmd 3 - ジャンプ
        /// </summary>
        private int Jump(VoiceParams voice)
        {
            voice.Duration = 1;     // $cd7

            // $cda
            voice.SequencePtr = ResolveAddr(voice);
            return 1;   // $ce3
        }

        /// <summary>
        /// $ce6: vcmd 4 - サブルーチン呼び出し
        /// </summary>
        private int Call(VoiceParams voice)
        {
            voice.Duration = 1;     // $ce6
            voice.CallStack.Push(((nuint)voice.SequencePtr, voice.SequencePtr[1]));   // $ce9
            voice.SequencePtr += 2;
            voice.SequencePtr = ResolveAddr(voice);  // $d1c
            return 1;   // $b56
        }

        /// <summary>
        /// $cff: vcmd 21 - サブルーチン呼び出し(1回)
        /// </summary>
        private int CallOnce(VoiceParams voice)
        {
            voice.Duration = 1;     // $cff
            // vcmd 05側で一括処理できるようあらかじめアドレスをデクリメントしてスタックに積む
            voice.CallStack.Push(((nuint)voice.SequencePtr - 1, 1)); // $d02
            voice.SequencePtr++;
            voice.SequencePtr = ResolveAddr(voice);  // $d1c
            return 1;
        }

        /// <summary>
        /// $d34: vcmd 5 - サブルーチン終端
        /// </summary>
        private int Return(VoiceParams voice)
        {
            voice.Duration = 1; // $d34
            (nuint ptr, byte count) = voice.CallStack.Pop();    // $d37
            byte cmd = *(byte*)ptr; // $d3d
            count--;            // $d45
            if (count != 0)
            {
                voice.SequencePtr = (byte*)ptr + 2;  // $d49
                voice.SequencePtr = ResolveAddr(voice);
            }
            else voice.SequencePtr += 4; // $d6a
            return 1;
        }

        private byte* ResolveAddr(VoiceParams voice)
        {
            ushort address = *(ushort*)voice.SequencePtr;
            address -= voice.tableEntry;
            return voice.tableEntry switch
            {
                SfxEntry => sfxData + address,
                ExtraSfxEntry => extraSfxData + address,
                _ => sequenceData + address
            };
        }

        /// <summary>
        /// $d70: vcmd 6 - デュレーション固定
        /// </summary>
        private int EnableDefaultDuration(VoiceParams voice)
        {
            voice.Duration = 1;         // $d70
            voice.SequencePtr++;
            if (voice.UseLongDuration)  // $d78
            {
                // $d73, $d7d
                voice.DefaultDuration = (ushort)((voice.SequencePtr[0] << 8) | voice.SequencePtr[1]);
                voice.SequencePtr += 2;
            }
            else
            {
                voice.DefaultDuration = *voice.SequencePtr;  // $d73
                voice.SequencePtr++;
            }
            return 1;
        }

        /// <summary>
        /// $d8f: vcmd 7 - デュレーション固定解除
        /// </summary>
        private int DisableDefaultDuration(VoiceParams voice)
        {
            voice.DefaultDuration = 0;  // $d90
            voice.Duration = 1;         // $ddf
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $d9b: vcmd 8 - ピッチベンド(上り)
        /// </summary>
        private int EnablePitchBendUp(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                voice.SequencePtr[3],
                (sbyte)voice.SequencePtr[4],     // $d9c
                voice.SequencePtr[5]);
            voice.SequencePtr += 6;      // $dd0
            return 1;
        }

        /// <summary>
        /// $da2: vcmd 9 - ピッチベンド(下り)
        /// </summary>
        private int EnablePitchBendDown(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                voice.SequencePtr[3],
                -(sbyte)voice.SequencePtr[4],    // $da3
                voice.SequencePtr[5]);
            voice.SequencePtr += 6;      // $dd0
            return 1;
        }

        private static void InitPitchBend(VoiceParams voice, byte delay, byte timeDelta, byte count, int pitchDelta, byte preBendCount)
        {
            voice.EffectFlags = voice.EffectFlags.SetFlag(0);   // $dad, $f56
            voice.Duration = 1;                         // $db5, $f5e
            voice.PitchBendDelay = delay;               // $db8, $f61
            voice.PitchBendTimeDelta = timeDelta;       // $dbd, $f66
            voice.PitchBendTotalCount = count;          // $dc3, $f6c
            voice.PitchBendDelta = (sbyte)pitchDelta;   // $daa, $f51
            voice.PitchBendPreBendCount = preBendCount; // $dc9, $f72
        }

        /// <summary>
        /// $dd6: vcmd a - ピッチベンド無効
        /// </summary>
        private int DisablePitchBend(VoiceParams voice)
        {
            voice.EffectFlags = voice.EffectFlags.ClearFlag(0);     // $dd7
            voice.Duration = 1;     // $ddf
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $deb: vcmd b - テンポ設定
        /// </summary>
        private int SetTempo(VoiceParams voice)
        {
            voice.SequencePtr++;
            tempo = *voice.SequencePtr;  // $dee
            voice.Duration = 1;         // $df2
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $df8: vcmd c - テンポ加算
        /// </summary>
        private int AddTempo(VoiceParams voice)
        {
            voice.SequencePtr++;
            tempo += *voice.SequencePtr; // $dfb
            voice.Duration = 1;         // $df2
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e05: vcmd e - ピッチLFO解除
        /// </summary>
        private int DisablePitchLfo(VoiceParams voice)
        {
            voice.EffectFlags = voice.EffectFlags.ClearFlag(1);   // $e06
            voice.Duration = 1;     // $e0e
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $c73: vcmd d - ピッチLFO(ディレイなし)
        /// </summary>
        private int EnablePitchLfo(VoiceParams voice)
        {
            InitPitchLfo(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                (sbyte)voice.SequencePtr[3],
                0); // $e12
            voice.SequencePtr += 4;
            return 1;
        }

        /// <summary>
        /// $cac: vcmd f - ピッチLFO
        /// </summary>
        private int EnablePitchLfoWithDelay(VoiceParams voice)
        {
            InitPitchLfo(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                (sbyte)voice.SequencePtr[3],
                voice.SequencePtr[4]);   // $e1b
            voice.SequencePtr += 5;
            return 1;   // $cd7
        }

        /// <summary>
        /// $e25: ピッチLFO設定
        /// </summary>
        private void InitPitchLfo(VoiceParams voice, byte length, byte rate, sbyte depth, byte delay)
        {
            voice.EffectFlags = voice.EffectFlags.SetFlag(1);   // $e28
            voice.Duration = 1;                         // $e30
            voice.PitchLfoLength = length;              // $e33
            voice.PitchLfoRate = rate;                  // $e38
            voice.PitchLfoDepth = depth;                // $e3e
            voice.PitchLfoDelay = delay;                // $e25
        }

        /// <summary>
        /// $e45: vcmd 10 - ADSR設定
        /// </summary>
        private int SetAdsr(VoiceParams voice)
        {
            voice.Duration = 1;     // $e45
            voice.SequencePtr++;
            voice.Adsr = *(ushort*)voice.SequencePtr;    // $e4e
            voice.SequencePtr += 2;
            return 1;
        }

        /// <summary>
        /// $e5a: vcmd 1c - 特殊ノート1を設定
        /// </summary>
        private int SetDefaultNote1(VoiceParams voice) 
        {
            voice.SequencePtr++;
            voice.DefaultNote1=*voice.SequencePtr;   // $e5b
            voice.Duration = 1;     // $e6b
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e5a: vcmd 1d - 特殊ノート1を設定
        /// </summary>
        private int SetDefaultNote2(VoiceParams voice)
        {
            voice.SequencePtr++;
            voice.DefaultNote1 = *voice.SequencePtr;   // $e5b
            voice.Duration = 1;     // $e6b
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e71: vcmd 12 - チューニング
        /// </summary>
        private int Detune(VoiceParams voice)
        {
            voice.Duration = 1;     // $e71
            voice.SequencePtr++;
            voice.Tuning = (sbyte)*voice.SequencePtr;    // $e74
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e7b: vcmd 13 - トランスポーズ
        /// </summary>
        private int Transpose(VoiceParams voice)
        {
            voice.Duration = 1;     // $e7b
            voice.SequencePtr++;
            voice.Transpose = (sbyte)*voice.SequencePtr; // $e80
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e88: vcmd 14 - 相対トランスポーズ
        /// </summary>
        private int TransposeRelative(VoiceParams voice)
        {
            voice.Duration = 1;     // $e88
            voice.SequencePtr++;
            voice.Transpose += (sbyte)*voice.SequencePtr;    // $e8b
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $e97: vcmd 15 - エコー設定
        /// </summary>
        private int SetEchoParams(VoiceParams voice)
        {
            voice.SequencePtr++;
            dsp.Feedback = (sbyte)*voice.SequencePtr;            // $e98
            voice.SequencePtr++;
            dsp.EchoVolumeL = evolL = (sbyte)*voice.SequencePtr; // $ea1
            voice.SequencePtr++;
            dsp.EchoVolumeR = evolR = (sbyte)*voice.SequencePtr; // $eaf
            voice.SequencePtr++;
            dsp.Flags = dspFlags = 0;   // $eb7 (エコーバッファ書き換え許可)
            return 1;
        }

        /// <summary>
        /// $ec4: vcmd 16 - エコー有効
        /// </summary>
        private int EchoOn(VoiceParams voice)
        {
            voice.Duration = 1;     // $ec4
            dsp.EchoOn = dsp.EchoOn.SetFlag(voice.ID % PhysicalVoiceCount); // $ec7
            voice.EchoOn = true;    // $ed1
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $edc: vcmd 17, 30, 32 - エコー無効
        /// </summary>
        private int EchoOff(VoiceParams voice)
        {
            dsp.EchoOn = dsp.EchoOn.ClearFlag(voice.ID % PhysicalVoiceCount);   // $edd
            voice.Duration = 1;     // $eee
            voice.EchoOn = true;    // $ee9
            voice.SequencePtr++; 
            return 1;
        }

        /// <summary>
        /// $ef6: vcmd 18 - エコーフィルタ設定
        /// </summary>
        private int SetFir(VoiceParams voice)
        {
            voice.Duration = 1;     // $ef6
            voice.SequencePtr++;
            dsp.Fir = *(long*)voice.SequencePtr; // $ef9
            voice.SequencePtr += 8;  // $f0a
            return 1;
        }

        /// <summary>
        /// $f10: vcmd 19 - ノイズクロック設定
        /// </summary>
        private int SetNoiseClock(VoiceParams voice)
        {
            voice.Duration = 1;     // $f10
            voice.SequencePtr++;
            noiseClock = *voice.SequencePtr;             // $f15
            dsp.Flags = (byte)(noiseClock | dspFlags);  // $f18
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $f23: vcmd 1a - ノイズ有効
        /// </summary>
        private int NoiseOn(VoiceParams voice)
        {
            dsp.NoiseOn = dsp.NoiseOn.SetFlag(voice.ID % PhysicalVoiceCount);   // $f24
            voice.Duration = 1;     // $f2e
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $f34: vcmd 1b - ノイズ無効
        /// </summary>
        private int NoiseOff(VoiceParams voice)
        {
            dsp.NoiseOn = dsp.NoiseOn.ClearFlag(voice.ID % PhysicalVoiceCount); // $f35
            voice.Duration = 1;     // $f2e
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $f44: vcmd 26 - ピッチベンド(下り)
        /// </summary>
        private int EnableSimplePitchBendDown(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                (byte)(voice.SequencePtr[3] << 1),
                -(sbyte)voice.SequencePtr[4],
                voice.SequencePtr[3]);
            voice.SequencePtr += 5;  // $f76
            return 1;
        }

        /// <summary>
        /// $f4e: vcmd 27 - ピッチベンド(上り)
        /// </summary>
        private int EnableSimplePitchBendUp(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],
                voice.SequencePtr[2],
                (byte)(voice.SequencePtr[3] << 1),
                (sbyte)voice.SequencePtr[4],
                voice.SequencePtr[3]);
            voice.SequencePtr += 5;      // $f76
            return 1;
        }

        /// <summary>
        /// $f7c: vcmd 2b - 16ビットデュレーション有効
        /// </summary>
        private int EnableLongDuration(VoiceParams voice)
        {
            voice.Duration = 1;             // $f7c
            voice.UseLongDuration = true;   // $f80
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $f86: vcmd 2c - 16ビットデュレーション無効
        /// </summary>
        private int DisableLongDuration(VoiceParams voice)
        {
            voice.Duration = 1;             // $f86
            voice.UseLongDuration = false;  // $f89
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $100b: 初期化
        /// </summary>
        private void Init()
        {
            sfx5PitchShift = 0; // $100d
            sfx5PrevPitchShift = 0; // $1011
            dsp.Flags = 0xe0;   // $1015
            evolL = dsp.EchoVolumeL = 0;    // $101b
            evolR = dsp.EchoVolumeR = 0;    // $1023
            dsp.Feedback = 0;   // $102b
            dsp.KeyOn = 0;      // $1030
            dsp.KeyOff = 0xff;  // $1035
            dsp.PitchModOn = 0; // $103b
            dsp.NoiseOn = 0;    // $1040
            dsp.EchoOn = 0;     // $1045
            mvolL = dsp.MasterVolumeL = 60; // $104c
            mvolR = dsp.MasterVolumeR = 60;
            mvolScale = 100;    // $105c

            for (int i = 0; i < PhysicalVoiceCount; i++)    // $1067
            {
                dsp.Voices[i].VolumeL = 127;    // $1069
                dsp.Voices[i].VolumeR = 127;    // $1070
                dsp.Voices[i].Adsr = 0;         // $1074
                dsp.Voices[i].Gain = 0;         // $1082
                voices[i].Reset(trackAddr);
            }

            val_e7 = val_e8 = 0xff; // $108c
            t0target = 100;         // $1092
            dspFlags = 0x20;        // $1096
            val_0a = 0;             // $10a2
            noiseClock = 0;         // $10a4

            tempo = trackAddr[0x10];    // $10e1
            sfxTempo = trackAddr[0x11]; // $10e5
            tempoAccm = 0;              // $10ec
            sfxTempoAccm = 0;           // $10ee
            dsp.Flags = 0x20;           // $10f3
        }

        /// <summary>
        /// $10f7: SE再生
        /// </summary>
        private void PlaySfx(byte sfxID, byte voiceID)
        {
            // SFX番号から汎用SFXテーブルまたは追加SFXテーブルからシーケンスアドレスをフェッチする
            // 00-5Fは汎用テーブル、60-7Fは追加テーブルを使用する
            // 各テーブルとも先頭アドレスにテーブルサイズが格納されている

            byte* table;
            ushort tableEntry;
            if (sfxID < 0x60)   // $10f8
            {
                if (sfxID >= *sfxData)  // $10fc
                    sfxID = 0;          // $110d
                table = sfxData + 2;    // $1179
                tableEntry = SfxEntry;
            }
            else
            {
                sfxID -= 0x60;              // $1104
                if (sfxID >= *extraSfxData) // $1105
                    sfxID = 0;              // $110d
                table = extraSfxData + 2;   // $1179
                tableEntry = ExtraSfxEntry;
            }

            // $1111

            voices[voiceID].IsSfxActive = true; // $1114
            dsp.NoiseOn = dsp.NoiseOn.ClearFlag(voiceID);   // $1119
            voiceID += 8;   // $1125 (SFX用の論理チャンネルID)

            VoiceParams voice = voices[voiceID];
            voice.ResetForSfx(table, sfxID, tableEntry);
            dsp.EchoOn = dsp.EchoOn.ClearFlag(voiceID - 8); // $118c
        }

        public class VoiceParams
        {
            public ushort tableEntry;
            public int ID { get; init; }
            public byte DefaultNote1 { get; set; }  // $0c+x
            public byte DefaultNote2 { get; set; }  // $14+x
            public ushort Duration { get; set; }    // $24+x(H), $34+x(L)
            public byte* SequencePtr { get; set; }   // $44+x(L), $54+x(H)
            public sbyte Tuning { get; set; }       // $64+x
            public ushort Pitch { get; set; }       // $84+x(L), $74+x(H)
            public byte PitchBendTotalCounter { get; set; }     // $94+x
            public byte PitchLfoCounter { get; set; }           // $a4+x
            public byte PitchLfoDeltaTimeCounter { get; set; }  // $b4+x
            public byte PitchLfoDelayCounter { get; set; }      // $c4+x
            public byte PitchBendCurrentTimeDelta { get; set; } // $+100x
            public bool IsActive { get; set; }      // $110+x
            public ushort DefaultDuration { get; set; } // $120+x(L), $130+x(H)
            public sbyte Transpose { get; set; }    // $140+x
            public byte EffectFlags { get; set; }       // $150+x
            public byte PitchBendDelay { get; set; }            // $160+x
            public byte PitchBendTimeDelta { get; set; }        // $170+x
            public byte PitchBendTotalCount { get; set; }       // $180+x
            public byte PitchBendPreBendCount { get; set; }     // $190+x
            public byte PitchBendDelayCounter { get; set; }     // $1a0+x
            public sbyte PitchBendDelta { get; set; }           // $1b0+x
            public byte PitchBendPreBendCounter { get; set; }   // $1c0+x
            public bool UseLongDuration { get; set; }   // $1d0+x
            public bool IsSfxActive { get; set; }       // $1e0+x
            public byte PitchLfoLength { get; set; }    // $200+x
            public byte PitchLfoRate { get; set; }      // $210+x
            public byte PitchLfoDelay { get; set; }     // $220+x
            public sbyte PitchLfoDepth { get; set; }    // $234+x
            public byte Instrument { get; set; }    // $244+x (SRCN)
            public sbyte VolumeL { get; set; }      // $254+x
            public sbyte VolumeR { get; set; }      // $264+x
            public ushort Adsr { get; set; }        // $274+x(L), $284+x(H)
            public bool EchoOn { get; set; }        // $294+x
            public byte VolumeLfoDelayCounter { get; set; }     // $2a4+x
            public byte VolumeLfoDeltaTimeCounter { get; set; } // $2b4+x
            public byte VolumeLfoRate { get; set; }             // $2c4+x
            public sbyte VolumeLfoDepth { get; set; }           // $2d4+x
            public byte VolumeLfoCounter { get; set; }          // $2e4+x
            public byte VolumeLfoLength { get; set; }           // $2f4+x
            public byte VolumeLfoDelay { get; set; }            // $304+x
            public sbyte VolumeLfoInitVolL { get; set; }        // $314+x
            public sbyte VolumeLfoInitVolR { get; set; }        // $324+x
            public Stack<(nuint ptr, byte count)> CallStack { get; set; } = []; // $d4+x(stack pointer), $3b4+y (H), $334+y (L), $434+y (repeat counter)

            /// <summary>
            /// $10a9: チャンネル初期化(通常)
            /// </summary>
            public void Reset(byte* sequence)
            {
                tableEntry = SequenceEntry;
                Duration = 1;               // $10a9
                IsActive = true;            // $10ad
                SequencePtr = sequence + ((ushort*)sequence)[ID] - SequenceEntry;    // $10b0
                CallStack.Clear();          // $10b9
                UseLongDuration = false;    // $10bf
                DefaultDuration = 0;        // $10c4
                EffectFlags = 0;                // $10ca 
                Transpose = 0;              // $10cd
                Tuning = 0;                 // $10d0
                IsSfxActive = false;        // $10d2
                EchoOn = false;             // $10d5
            }

            /// <summary>
            /// $1129: チャンネル初期化(効果音)
            /// </summary>
            public void ResetForSfx(byte* sfxTable, byte sfxID, ushort tableEntry)
            {
                this.tableEntry = tableEntry;
                CallStack.Clear();          // $1129
                IsActive = true;            // $1131
                DefaultDuration = 0;        // $1135
                UseLongDuration = false;    // $113d
                IsSfxActive = false;        // $1140
                EffectFlags = 0;                // $1143
                Transpose = 0;              // $1146
                EchoOn = false;             // $1149
                Tuning = 0;                 // $114c
                VolumeL = 0x7f;             // $1150
                VolumeR = 0x7f;             // $1153
                VolumeLfoInitVolL = 0x7f;   // $1156
                VolumeLfoInitVolR = 0x7f;   // $1159
                Adsr = 0xe08e;              // $115c
                SequencePtr = sfxTable + ((ushort*)sfxTable)[sfxID + 1] - tableEntry;    // $1166
                Duration = 2;               // $113b, $1188

            }
        }
    }
}