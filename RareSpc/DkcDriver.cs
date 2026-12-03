namespace RareSpc
{
    internal unsafe class DkcDriver
    {
        private const int LogicalVoiceCount = 16;   // 論理的なチャンネル数(BGM 8ch + SFX 8ch)
        private const int PhysicalVoiceCount = 8;   // 物理的なチャンネル数(DCP700 8ch)
        private const int SequenceEntry = 0x12a0;
        private const int SfxEntry = 0x2380;

        private static readonly ushort[] PitchTable = [0x0000,
            // C    C#/Db   D       D#/Eb   E       F       F#/Gb   G       G#/Ab   A       A#/Bb   B   
            0x0200, 0x021e, 0x023f, 0x0261, 0x0285, 0x02ab, 0x02d4, 0x02ff, 0x032d, 0x035d, 0x0390, 0x03c7, // oct.3
            0x0400, 0x043d, 0x047d, 0x04c2, 0x050a, 0x0557, 0x05a8, 0x05fe, 0x065a, 0x06ba, 0x0721, 0x078d, // oct.4
            0x0800, 0x087a, 0x08fb, 0x0984, 0x0a14, 0x0aae, 0x0b50, 0x0bfd, 0x0cb3, 0x0d74, 0x0e41, 0x0f1a, // oct.5
            0x1000, 0x10f4, 0x11f6, 0x1307, 0x1429, 0x155c, 0x16a1, 0x17f9, 0x1966, 0x1ae9, 0x1c82, 0x1e34, // oct.6
            0x2000, 0x21e7, 0x23eb, 0x260e, 0x2851, 0x2ab7, 0x2d41, 0x2ff2, 0x32cc, 0x35d1, 0x3904, 0x3c68, // oct.7
            0x3fff];    // $11e1

        private readonly Spc700 spc = new();
        private readonly Dsp700 dsp = new();
        private readonly VoiceParams[] voices = new VoiceParams[LogicalVoiceCount];
        private byte* sequenceData;
        private byte* sfxData;
        private ushort fadeVol;     // $0b
        private ushort fadeStep;    // $0d
        private byte noiseClock;    // $0e
        private byte dspFlags;      // $0f
        private readonly (sbyte l, sbyte r, ushort adsr)[] presets = new (sbyte, sbyte, ushort)[5]; // $10+x(L), $15+x(R), $1a+x(ADSR1), $1f+x(ADSR2)
        private byte driverActive;  // $24
        private bool isMonaural;     // $25
        private short tempoAccm;    // $26, $28(carry)
        private byte tempo;         // $27
        private short sfxTempoAccm; // $29, $2b(carry)
        private byte sfxTempo;      // $2a
        private byte t0Target;      // $ec
        private byte jumpCondition; // $ed
        private sbyte mvolL;        // $230
        private sbyte mvolR;        // $231
        private sbyte evolL;        // $232
        private sbyte evolR;        // $233
        private byte lastCommand;   // $4d6
        private byte commandParam;  // $4d8
        private readonly byte[] SrcnTable = new byte[256];  // $4e0

        public DkcDriver()
        {
            for (int i = 0; i < LogicalVoiceCount; i++)
                voices[i] = new VoiceParams() { ID = i };
        }

        /// <summary>
        /// $4b8: ローダー
        /// </summary>
        public void Upload()
        {
            while (true)
            {
                byte sync = spc.CpuIO0;     // $4ba
                while (sync == lastCommand) // $4bc
                    sync = spc.CpuIO0;

                lastCommand = sync;     // $4c1
                if (!sync.GetFlag(0)) break;    // $4c4, $4c6
                ushort targetAddr = (ushort)(spc.CpuIO2 | (spc.CpuIO3 << 8));
                // ram[targetAddr] = spc.CpuIO1;    // $4c8
                spc.CpuIO0 = sync;      // $4cc
            }
            Boot(); // $4d3: jmp [$00f6+x]
        }

        /// <summary>
        /// $4b8: ローダー
        /// </summary>
        public void Play(byte* sequenceData, byte* sfxData)
        {
            this.sequenceData = sequenceData;
            this.sfxData = sfxData;
            Boot(); // $4d3: jmp [$00f6+x]
        }

        /// <summary>
        /// $5e0: SPC700初期化
        /// </summary>
        public void Boot()
        {
            // $5e0 スタック初期化
            // $5e4 ポート初期化
            lastCommand = spc.CpuIO0;
            spc.CpuIO0 = lastCommand;

            Init();     // $5eb: call $1071

            driverActive = 0;   // $5ee
            jumpCondition = 0;  // $5f1
            isMonaural = false;  // $5f4
            spc.Control = 0;    // $5f8 (全タイマー停止)
            spc.CpuIO1 = 0xff;  // $5cb (待機状態である旨をS-CPUへ通知)

            MainLoop();
        }

        /// <summary>
        /// $5fe: メインループ
        /// </summary>
        private void MainLoop()
        {
            while (true)
            {
                byte currentCommand = spc.CpuIO0;   // $5fe
                if (currentCommand != lastCommand)  // $601
                {
                    commandParam = spc.CpuIO2;      // $606
                    byte command = spc.CpuIO1;      // $60b
                    lastCommand = currentCommand;   // $60d
                    spc.CpuIO0 = currentCommand;    // $60f (S-CPUへ受信成功を通知)

                    switch (command)
                    {
                        case 0xff:      // $612
                            StopAll();  // $616: jmp $0717 
                            return;     // $746: jmp $04b8 (ローダーへ処理を渡してデータ待機状態へ戻る)

                        case 0xfe:      // $619
                            driverActive = 1;   // $63b
                            spc.Control = 0;    // $63e
                            break;      // ->$641

                        case 0xfd:      // $61d
                            jumpCondition = commandParam;   // 62d
                            goto label_64f; // $632: bra $064f

                        case 0xfc:      // $621
                            isMonaural = commandParam != 0;  // $634
                            goto label_64f; // $639: bra $064f

                        default:        // $625
                            PlaySfx(command, commandParam); // $628: cal $1173
                            goto label_64b; // $62b: bra $064b
                    }
                }

                if (driverActive == 0) continue;    // $641
                spc.T0Target = t0Target;    // $645
                spc.Control = 1;            // $648 (T0有効)

            label_64b:
                while (spc.T0Out == 0) { }

            label_64f:
                spc.Control = 1;    // T0有効
                Update();           // $652
            }

        }

        /// <summary>
        /// $652: ティック更新
        /// </summary>
        private void Update()
        {
            // テンポ加算器は実際には8ビットで、キャリーフラグをror命令で$28ないし$2bに格納する                            
            tempoAccm &= 0xff;          // $652: mov $28, #$0 (キャリークリア)
            tempoAccm += tempo;         // $655
            sfxTempoAccm &= 0xff;       // $65b: mov $2b, #$0 (キャリークリア)
            sfxTempoAccm += sfxTempo;   // $65e

            if (tempoAccm >= 0x100)     // $664
            {
                ushort fadeTarget = 0xff;   // $668
                if (fadeVol != fadeTarget)  // $674
                {
                    if (fadeVol > fadeTarget)   // $676
                    {
                        // $678
                        fadeVol = fadeTarget;
                    }
                    else
                    {
                        // $682
                        if (fadeStep == 0) goto voice_loop;   // $684: bra $06de

                        int nextFade = fadeVol + fadeStep;  // $686
                        fadeVol = (nextFade >= fadeTarget) ? fadeTarget : (ushort)nextFade; // $68c
                    }

                    // $690
                    byte fadeOffset = (byte)fadeVol;
                    dsp.MasterVolumeL = (sbyte)Math.Max(0, (byte)mvolL - fadeOffset); // $69e
                    dsp.MasterVolumeR = (sbyte)Math.Max(0, (byte)mvolR - fadeOffset); // $6ae
                    dsp.EchoVolumeL = (sbyte)Math.Max(0, (byte)evolL - fadeOffset);   // $6be
                    dsp.EchoVolumeR = (sbyte)Math.Max(0, (byte)evolR - fadeOffset);   // $6ce
                }
            }

        voice_loop:
            for (int i = 0; i < PhysicalVoiceCount; i++)    // $6de
            {
                // $6de
                if (tempoAccm < 0x100)  // $6e0
                    ProcLfo(voices[i]); // $6e4
                else
                {
                    // $6e9
                    while (ProcSequence(voices[i]) != 0) { }
                }

                // $6f0
                if (voices[i].IsSfxActive)
                {
                    if (sfxTempoAccm < 0x100)   // $6fb
                        ProcLfo(voices[i + 8]); // $6ff
                    else
                    {
                        // $704
                        while (ProcSequence(voices[i + 8]) != 0) { }
                    }
                }
            }
        }

        /// <summary>
        /// $717: 全チャンネル停止
        /// </summary>
        private void StopAll()
        {
            dsp.KeyOff = 0xff;      // $717
            spc.Control = 0;        // $71d (全タイマー停止)
            spc.T1Target = 0xc8;    // $720
            spc.Control = 2;        // $723 (T1有効)
            while (spc.T1Out == 0) { }  // $726
            dsp.Flags = 0xa0;       // $72a (ミュート状態・エコー無効)
            dsp.EchoOn = 0;         // $730
            dsp.EchoVolumeL = 0;    // $737
            dsp.EchoVolumeR = 0;    // $73c
            spc.CpuIO1 = 0;         // $741
            lastCommand = 0;        // $743
        }

        /// <summary>
        /// $749: シーケンス処理
        /// </summary>
        private int ProcSequence(VoiceParams voice)
        {
            if (!voice.IsActive)
                return 0;   // $74e

            // 実際のドライバはノートイベントの長さを上位バイトと下位バイトに分けて管理している
            // 下位8ビットをデクリメントした後、その値と上位バイトの値で処理を割り振っているが、
            // その内容は上位バイトへの繰り下がりの処理を正しく扱うだけのコード。
            voice.Duration--;       // $751
            switch (voice.Duration)
            {
                case 0:     // $765
                    // $769
                    return ProcSeqCmd(voice);   // $76b

                case 1:     // $755
                    if (voice.IsSfxActive)  // $76f, $773
                        break;  // $771, $776: bra $0780
                    dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $778
                    break;  // -> $780 (fallthrough)

                case unchecked((ushort)-1):     // $759
                    // $75d
                    // オーバーフローした時(基本しない)用のコード
                    // 実際のドライバでは8ビット管理なので、16ビットの長さを使う場合は上位バイトの繰り下げ処理を行う
                    return ProcSeqCmd(voice);   // $75f

            }

            // $780
            ProcLfo(voice); // $780
            return 0;   // $783
        }

        /// <summary>
        /// $786: シーケンスインタプリタ
        /// </summary>
        private int ProcSeqCmd(VoiceParams voice)
        {
            sbyte cmd = (sbyte)*voice.SequencePtr;   // $786
            if (cmd >= 0)   // $792
            {
                // 0x00-0x7f: コマンドイベント
                // $796
                return cmd switch   // $799: jmp ($100f+x)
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
                    0x11 => SetMasterVolume(voice),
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
                    0x1c => SetPreset1(voice),
                    0x1d => SetPreset2(voice),
                    0x1e => SetPreset3(voice),
                    0x1f => SetPreset4(voice),
                    0x20 => SetPreset5(voice),
                    0x21 => LoadPreset1(voice),
                    0x22 => LoadPreset2(voice),
                    0x23 => LoadPreset3(voice),
                    0x24 => LoadPreset4(voice),
                    0x25 => LoadPreset5(voice),
                    0x26 => EnableSimplePitchBendDown(voice),
                    0x27 => EnableSimplePitchBendUp(voice),
                    0x28 => SetInstrumentAndVolume(voice),
                    0x29 => FadeOut(voice),
                    0x2a => SetTimer0(voice),
                    0x2b => EnableLongDuration(voice),
                    0x2c => DisableLongDuration(voice),
                    0x2d => TableJump(voice),
                    0x2e => SetIndex(voice),
                    0x2f => EnableVolumeLfo(voice),
                    0x30 => DisableVolumeLfo(voice),
                    _ => 1,
                };
            }
            else
            {
                // 0x80-0xff: ノートイベント
                ProcNote(voice, (byte)cmd); // $79c
                ProcLfo(voice);     // $79f
                return 0;       // $7a2
            }
        }

        /// <summary>
        /// $7a5: ノートイベント処理
        /// </summary>
        private void ProcNote(VoiceParams voice, byte note)
        {
            if (note == 0x80)
            {
                // 休符
                if (!voice.IsSfxActive)  // $7a9
                {
                    dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $7ae
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = 0;            // $7b6
                }
            }
            else
            {
                // 音符
                // $7c9
                int noteNo = voice.Transpose + note;    // $7c9
                noteNo &= 0x7f;
                int pitch = PitchTable[noteNo];         // $7de, $80f
                if (voice.Tuning != 0)  // $7cf
                {
                    // $7d3 - $80b
                    int delta = (byte)((pitch * Math.Abs((int)voice.Tuning)) >> 10);
                    pitch += voice.Tuning < 0 ? -delta : delta;
                }

                // $81a
                if (!voice.IsSfxActive) // $821
                {
                    dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeL = voice.VolumeL;  // $829
                    dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeR = voice.VolumeR;  // $830

                    if (voice.EffectFlags.GetFlag(0))   // $837 
                    {
                        voice.PitchBendDelayCounter = voice.PitchBendDelay;             // $83e
                        voice.PitchBendCurrentTimeDelta = voice.PitchBendTimeDelta;     // $844
                        voice.PitchBendTotalCounter = voice.PitchBendTotalCount;        // $84a
                        voice.PitchBendPreBendCounter = voice.PitchBendPreBendCount;    // $84f
                    }

                    if (voice.EffectFlags.GetFlag(1))   // $855
                    {
                        voice.PitchLfoDepth = (sbyte)Math.Abs((int)voice.PitchLfoDepth);    // $85c
                        voice.PitchLfoCounter = (byte)(voice.PitchLfoLength >> 1);  // $867
                        voice.PitchLfoDeltaTimeCounter = voice.PitchLfoRate;        // $86d
                        voice.PitchLfoDelayCounter = voice.PitchLfoDelay;           // $872
                    }

                    if (voice.EffectFlags.GetFlag(2))   // $877
                    {
                        voice.VolumeLfoDepth = (sbyte)Math.Abs((int)voice.VolumeLfoDepth);  // $87e
                        voice.VolumeLfoCounter = (byte)(voice.VolumeLfoLength >> 1);    // $889
                        voice.VolumeLfoDeltaTimeCounter = voice.VolumeLfoRate;  // $890
                        voice.VolumeLfoDelayCounter = voice.VolumeLfoDelay;     // $896
                        voice.VolumeL = voice.VolumeLfoInitVolL;    // $89c
                        voice.VolumeR = voice.VolumeLfoInitVolR;    // $8a2
                    }

                    // キーオン
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch = (ushort)pitch;  // $8a8
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Srcn = voice.Instrument;              // $8b8
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Adsr = voice.Adsr;                    // $8bf
                    dsp.Voices[voice.ID % PhysicalVoiceCount].Gain = 0x7f;                          // $8cd
                    dsp.KeyOff = 0;                                                                 // $8d0
                    dsp.KeyOn = (byte)(1 << (voice.ID % PhysicalVoiceCount));                       // $8d6
                }
            }

            // $8de
            if ((byte)voice.DefaultDuration != 0)   // 固定デュレーションが256の倍数だと固定デュレーション無効として扱われる(元実装のバグ)
            {
                voice.Duration = voice.DefaultDuration; // $8e6
                // $8f0: bra $909
                voice.SequencePtr++;     // $909
            }
            else
            {
                // $8f2
                voice.SequencePtr++;
                if (voice.UseLongDuration)  // $8f8
                {
                    voice.Duration = (ushort)((voice.SequencePtr[0] << 8) | voice.SequencePtr[1]);    // $8f6, $8fd (Big Endian!!)
                    voice.SequencePtr += 2;  // $907
                }
                else
                {
                    voice.Duration = voice.SequencePtr[0];    // $8f6
                    voice.SequencePtr++;     // $907
                }
            }
        }

        /// <summary>
        /// $917: LFO・ピッチベンド処理
        /// </summary>
        private void ProcLfo(VoiceParams voice)
        {
            if (voice.EffectFlags.GetFlag(0))
                ProcPitchBend(voice);

            // $9a4
            if (voice.EffectFlags.GetFlag(1))
                ProcPitchLfo(voice);

            // $9fe
            if (voice.EffectFlags.GetFlag(2))
                ProcVolumeLfo(voice);
        }

        /// <summary>
        /// $921: ピッチベンド処理
        /// </summary>
        private void ProcPitchBend(VoiceParams voice)
        {
            // $921
            if (voice.PitchBendDelayCounter != 0)
            {
                if (voice.PitchBendDelayCounter == 0xff) return;   // $926: beq $9a4
                voice.PitchBendDelayCounter--;     // $92a
                if (voice.PitchBendDelayCounter != 0) return;      // $92e: bne $9a4

                // ピッチベンド開始
                voice.PitchBendCurrentTimeDelta = 1;    // $930
            }

            // $935
            if (--voice.PitchBendCurrentTimeDelta != 0) return; // $93c: bne $9a4

            voice.PitchBendCurrentTimeDelta = voice.PitchBendTimeDelta; // $93e
            if (voice.PitchBendPreBendCounter != 0)     // $944
            {
                voice.PitchBendPreBendCounter--;    // $949
                // デルタを符号反転して加算、つまりデルタを引く
                voice.Pitch = (ushort)(voice.Pitch - voice.PitchBendDelta);     // $94a
            }
            else voice.Pitch = (ushort)(voice.Pitch + voice.PitchBendDelta);    // $96b

            // $986
            if (!voice.IsSfxActive)
                dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch;  // $98b
            voice.PitchBendTotalCounter--;                  // $99b
            if (voice.PitchBendTotalCounter != 0) return;   //$99a
            voice.PitchBendDelayCounter = 0xff;             // $99f
        }

        /// <summary>
        /// $9ab: ピッチLFO(ビブラート)処理
        /// </summary>
        private void ProcPitchLfo(VoiceParams voice)
        {
            if (voice.PitchLfoDelayCounter != 0)
            {
                // $9af
                voice.PitchLfoDelayCounter--;
                return; // $9b1: bra $9fe
            }

            // $9b3
            voice.PitchLfoDeltaTimeCounter--;
            if (voice.PitchLfoDeltaTimeCounter != 0) return;            // $9b5
            voice.PitchLfoDeltaTimeCounter = voice.PitchLfoRate;        // $9b7
            voice.Pitch = (ushort)(voice.Pitch + voice.PitchLfoDepth);  // $9bc

            if (!voice.IsSfxActive)     // $9d7
                dsp.Voices[voice.ID % PhysicalVoiceCount].Pitch = voice.Pitch;  // $9dc

            voice.PitchLfoCounter--;    // $9ec
            if (voice.PitchLfoCounter != 0) return;             // $9ee: bne $09fe
            voice.PitchLfoCounter = voice.PitchLfoLength;       // $9f0
            voice.PitchLfoDepth = (sbyte)-voice.PitchLfoDepth;  // $9f5
        }

        /// <summary>
        /// $a05: ボリュームLFO(トレモロ)処理
        /// </summary>
        private void ProcVolumeLfo(VoiceParams voice)
        {
            if (voice.VolumeLfoDelayCounter != 0)
            {
                // $a0a
                voice.VolumeLfoDelayCounter--;
                return; // $a11: bra $0a68
            }

            // $a13
            voice.VolumeLfoDeltaTimeCounter--;
            if (voice.VolumeLfoDeltaTimeCounter != 0) return;       // $a1a: bne $0a68
            voice.VolumeLfoDeltaTimeCounter = voice.VolumeLfoRate;  // $a1c

            voice.VolumeL += voice.VolumeLfoDepth;  // $a22
            voice.VolumeR += voice.VolumeLfoDepth;  // $a2e

            if (!voice.IsSfxActive)  // $a37
            {
                dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeL = voice.VolumeL;  // $a3c
                dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeR = voice.VolumeR;  // $a49
            }

            voice.VolumeLfoCounter--;    // $a50
            if (voice.VolumeLfoCounter != 0) return; // $a57: bne $0a68
            voice.VolumeLfoCounter = voice.VolumeLfoLength;         // $a59
            voice.VolumeLfoDepth = (sbyte)-voice.VolumeLfoDepth;    // $a5f
        }

        /// <summary>
        /// $a69: vcmd 0 - チャンネル停止
        /// </summary>
        private int EndOfTrack(VoiceParams voice)
        {
            voice.IsActive = false;     // $a6c
            if (!voice.IsSfxActive)     // $a6f
                dsp.KeyOff = (byte)(1 << (voice.ID % PhysicalVoiceCount));  // $a74

            if (voice.ID >= PhysicalVoiceCount) // $a7c
            {
                int id = voice.ID - 8;
                voices[id].IsSfxActive = false;             // $a81
                dsp.NoiseOn = dsp.NoiseOn.ClearFlag(id);    // $a8e
                dsp.EchoOn = voices[id].EchoOn           // $a9a
                    ? dsp.EchoOn.SetFlag(id)        // $a9f
                    : dsp.EchoOn.ClearFlag(id);     // $aa8
            }

            return 0;   // $ab2
        }

        /// <summary>
        /// $ab5: vcmd 1 - プログラムチェンジ
        /// </summary>
        private int SetInstrument(VoiceParams voice) 
        {
            voice.Tuning = 0;   // $ab6
            voice.Duration = 1; // $aba
            voice.SequencePtr++;
            voice.Instrument = SrcnTable[*voice.SequencePtr];    // $ac0
            voice.SequencePtr++; // $acb
            return 1;           // $add
        }

        /// <summary>
        /// $ade: vcmd 2 - チャンネル音量設定
        /// </summary>
        private int SetVolume(VoiceParams voice)
        {
            voice.Duration = 1; // $adf
            voice.SequencePtr++;
            if (isMonaural)      // $ae7
            {
                // $aeb
                sbyte volume = (sbyte)((voice.SequencePtr[0] + voice.SequencePtr[1]) >> 1);
                voice.VolumeL = voice.VolumeR = volume;     // $af2
            }
            else
            {
                voice.VolumeL = (sbyte)voice.SequencePtr[0]; // $afe
                voice.VolumeR = (sbyte)voice.SequencePtr[1]; // $b03
            }

            // $ace
            voice.SequencePtr += 2;
            return 1;
        }

        /// <summary>
        /// $b0f: vcmd 3 - ジャンプ
        /// </summary>
        private int Jump(VoiceParams voice) 
        {
            voice.Duration = 1;     // $b10

            // $b18
            ushort address = *(ushort*)(voice.SequencePtr + 1);
            voice.SequencePtr = voice.ID < PhysicalVoiceCount 
                ? sequenceData + address - SequenceEntry 
                : sfxData + address - SfxEntry;
            return 1;   // $b21
        }

        /// <summary>
        /// $b24: vcmd 4 - サブルーチン呼び出し
        /// </summary>
        private int Call(VoiceParams voice) 
        {
            voice.Duration = 1;     // $b25
            voice.CallStack.Push(((nuint)voice.SequencePtr, voice.SequencePtr[1])); // $b2d
            
            // $b4e
            ushort address = *(ushort*)(voice.SequencePtr + 2);
            voice.SequencePtr = voice.ID < PhysicalVoiceCount
                ? sequenceData + address - SequenceEntry
                : sfxData + address - SfxEntry;
            return 1;   // $b56
        }

        /// <summary>
        /// $b59: vcmd 5 - サブルーチン終端
        /// </summary>
        private int Return(VoiceParams voice) 
        {
            voice.Duration = 1; // $b5a
            (nuint ptr, byte count) = voice.CallStack.Pop();
            voice.SequencePtr = (byte*)ptr;  // $b66
            if (--count != 0)       // $b73
            {

                // $b79
                ushort address = *(ushort*)(ptr + 2);
                voice.SequencePtr = voice.ID < PhysicalVoiceCount
                    ? sequenceData + address - SequenceEntry
                    : sfxData + address - SfxEntry;
                voice.CallStack.Push((ptr, count)); // $b8c
            }
            else
            {
                // $b99
                voice.SequencePtr = (byte*)ptr + 4;
            }
            return 1;
        }

        /// <summary>
        /// $b9f: vcmd 6 - デュレーション固定
        /// </summary>
        private int EnableDefaultDuration(VoiceParams voice) 
        {
            voice.Duration = 1;         // $ba0
            voice.SequencePtr++;
            if (voice.UseLongDuration)  // $bad
            {
                // $baa, $bb2
                voice.DefaultDuration = (ushort)((voice.SequencePtr[0] << 8) | voice.SequencePtr[1]);
                voice.SequencePtr+=2;    // $bbf
            }
            else 
            {
                voice.DefaultDuration = *voice.SequencePtr;  // $baa
                voice.SequencePtr++;     // $bbf
            }
            return 1;
        }

        /// <summary>
        /// $bc4: vcmd 7 - ディレーション固定解除
        /// </summary>
        private int DisableDefaultDuration(VoiceParams voice) 
        {
            voice.DefaultDuration = 0;  // $bc5
            voice.Duration = 1;         // $c44
            voice.SequencePtr++;         // $c4e
            return 1;
        }

        /// <summary>
        /// $bd0: vcmd 8 - ピッチベンド(上り)
        /// </summary>
        private int EnablePitchBendUp(VoiceParams voice) 
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],    // $be1
                voice.SequencePtr[2],    // $be7
                voice.SequencePtr[3],    // $bed
                (sbyte)voice.SequencePtr[4],     // $bf3
                voice.SequencePtr[5]);   // $bf9
            voice.SequencePtr += 6;      // $cfe
            return 1;
        }

        /// <summary>
        /// $c04: vcmd 9 - ピッチベンド(下り)
        /// </summary>
        private int EnablePitchBendDown(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],    // $c15
                voice.SequencePtr[2],    // $c1b
                voice.SequencePtr[3],    // $c21
                -(sbyte)voice.SequencePtr[4],    // $c27
                voice.SequencePtr[5]);   // $c30
            voice.SequencePtr += 6;      // $c35
            return 1;
        }

        /// <summary>
        /// $c3b: vcmd a - ピッチベンド無効
        /// </summary>
        private int DisablePitchBend(VoiceParams voice) 
        {
            voice.EffectFlags = voice.EffectFlags.ClearFlag(0);     // $c3c
            voice.Duration = 1;     // $c44
            voice.SequencePtr++;     // $c4e
            return 1;
        }

        /// <summary>
        /// $c51: vcmd b - テンポ設定
        /// </summary>
        private int SetTempo(VoiceParams voice) 
        {
            voice.SequencePtr++;
            tempo = *voice.SequencePtr;  // $c54
            voice.Duration = 1;         // $c58
            voice.SequencePtr++;         // $c63
            return 1;
        }

        /// <summary>
        /// $c66: vcmd c - テンポ加算
        /// </summary>
        private int AddTempo(VoiceParams voice) 
        {
            voice.SequencePtr++;
            tempo += *voice.SequencePtr; // $c67
            voice.Duration = 1;         // $c58
            voice.SequencePtr++;         // $c63
            return 1;
        }

        /// <summary>
        /// $c73: vcmd d - ピッチLFO(ディレイなし)
        /// </summary>
        private int EnablePitchLfo(VoiceParams voice) 
        {
            InitPitchLfo(voice,
                voice.SequencePtr[1],        // $c84
                voice.SequencePtr[2],        // $c8a
                (sbyte)voice.SequencePtr[3], // $c90
                0);                         // $c95
            voice.SequencePtr += 4;          // $c9a
            return 1;   // $c9d
        }

        /// <summary>
        /// $ca0: vcmd e - ピッチLFO解除
        /// </summary>
        private int DisablePitchLfo(VoiceParams voice) 
        {
            voice.EffectFlags = voice.EffectFlags.ClearFlag(1);   // $ca1
            voice.Duration = 1;     // $c44
            voice.SequencePtr ++;
            return 1;
        }

        /// <summary>
        /// $cac: vcmd f - ピッチLFO
        /// </summary>
        private int EnablePitchLfoWithDelay(VoiceParams voice) 
        {
            InitPitchLfo(voice,
                voice.SequencePtr[1],        // $cbd
                voice.SequencePtr[2],        // $cc3
                (sbyte)voice.SequencePtr[3], // $cc9
                voice.SequencePtr[4]);       // $ccf
            voice.SequencePtr += 5;          // $cd4
            return 1;   // $cd7
        }

        private void InitPitchLfo(VoiceParams voice, byte length, byte rate, sbyte depth, byte delay)
        {
            voice.EffectFlags = voice.EffectFlags.SetFlag(1);   // $c77, $cad
            voice.Duration = 1;                         // $c7c, $cb5
            voice.PitchLfoLength = length;              // $c86, $cbf
            voice.PitchLfoRate = rate;                  // $c8c, $cc5
            voice.PitchLfoDepth = depth;                // $c92, $ccb
            voice.PitchLfoDelay = delay;                // $c97, $ccf
        }

        /// <summary>
        /// $cda: vcmd 10 - ADSR設定
        /// </summary>
        private int SetAdsr(VoiceParams voice) 
        {
            voice.Duration = 1;     // $cbd
            voice.SequencePtr++;
            voice.Adsr = *(ushort*)voice.SequencePtr;    // $ce3
            voice.SequencePtr += 2;  // $cee
            return 1;
        }

        /// <summary>
        /// $cda: vcmd 11 - マスタ音量
        /// </summary>
        private int SetMasterVolume(VoiceParams voice) 
        {
            voice.Duration = 1;     // $cf8
            if (isMonaural)          // $d00
            {
                sbyte vol = (sbyte)((voice.SequencePtr[1] + voice.SequencePtr[2]) >> 1);  // $d04
                dsp.MasterVolumeL = (sbyte)voice.SequencePtr[1]; // 何故かDSPの左チャンネルだけ値が違う
                dsp.MasterVolumeR = vol; // $d10
                mvolL = mvolR = vol;     // $d0d
            }
            else
            {
                dsp.MasterVolumeL = mvolL = (sbyte)voice.SequencePtr[1]; // $d15
                dsp.MasterVolumeR = mvolR = (sbyte)voice.SequencePtr[2]; // $d1d
            }
            voice.SequencePtr += 3;  // $d27
            return 1;
        }

        /// <summary>
        /// $d2d: vcmd 12 - チューニング
        /// </summary>
        private int Detune(VoiceParams voice) 
        {
            voice.Duration = 1;     // $d2e
            voice.SequencePtr++;
            voice.Tuning = (sbyte)*voice.SequencePtr;    // $d36
            voice.SequencePtr++;     // $d3a
            return 1;
        }

        /// <summary>
        /// $d40: vcmd 13 - トランスポーズ
        /// </summary>
        private int Transpose(VoiceParams voice) 
        {
            voice.Duration = 1;     // $d41
            voice.SequencePtr++;
            voice.Transpose = (sbyte)*voice.SequencePtr; // $d49
            voice.SequencePtr++;     // $d4e
            return 1;
        }

        /// <summary>
        /// $d54: vcmd 14 - 相対トランスポーズ
        /// </summary>
        private int TransposeRelative(VoiceParams voice) 
        {
            voice.Duration = 1;     // $d54
            voice.SequencePtr++;
            voice.Transpose += (sbyte)*voice.SequencePtr;    // $d5d
            voice.SequencePtr++;     // $d66
            return 1;
        }

        /// <summary>
        /// $c6c: vcmd 15 - エコー設定
        /// </summary>
        private int SetEchoParams(VoiceParams voice)
        {
            voice.SequencePtr++;
            dsp.Feedback = (sbyte)*voice.SequencePtr;            // $d72
            voice.SequencePtr++;
            dsp.EchoVolumeL = evolL = (sbyte)*voice.SequencePtr; // $d76
            voice.SequencePtr++;
            dsp.EchoVolumeR = evolR = (sbyte)*voice.SequencePtr; // $d84
            voice.SequencePtr++;         // $d95
            dsp.Flags = dspFlags = 0;   // $d8c, $d90 (エコーバッファ書き換え許可)
            return 1;
        }

        /// <summary>
        /// $d9b: vcmd 16 - エコー有効
        /// </summary>
        private int EchoOn(VoiceParams voice) 
        {
            dsp.EchoOn = dsp.EchoOn.SetFlag(voice.ID % PhysicalVoiceCount); // $d9c
            voice.Duration = 1;     // $da6
            voice.EchoOn = true;    // $dae
            voice.SequencePtr++;     // $db1
            return 1;
        }

        /// <summary>
        /// $db6: vcmd 17 - エコー無効
        /// </summary>
        private int EchoOff(VoiceParams voice)
        {
            dsp.EchoOn = dsp.EchoOn.ClearFlag(voice.ID % PhysicalVoiceCount);   // $db7
            voice.Duration = 1;     // $dc3
            voice.EchoOn = false;   // $dc5
            voice.SequencePtr++;     // $dce
            return 1;
        }

        /// <summary>
        /// $dd3: vcmd 18 - エコーフィルタ設定
        /// </summary>
        private int SetFir(VoiceParams voice) 
        {
            voice.Duration = 1;     // $dd4
            voice.SequencePtr++;
            dsp.Fir = *(long*)voice.SequencePtr; // $ddc
            voice.SequencePtr += 8;  // $ded
            return 1;
        }

        /// <summary>
        /// $df3: vcmd 19 - ノイズクロック設定
        /// </summary>
        private int SetNoiseClock(VoiceParams voice)
        {
            voice.Duration = 1;     // $df4
            voice.SequencePtr++;
            noiseClock = *voice.SequencePtr;             // $dfe
            dsp.Flags = (byte)(noiseClock | dspFlags);  // $dfc
            voice.SequencePtr++;     // $e07
            return 1;
        }

        /// <summary>
        /// $e0d: vcmd 1a - ノイズ有効
        /// </summary>
        private int NoiseOn(VoiceParams voice)
        {
            dsp.NoiseOn = dsp.NoiseOn.SetFlag(voice.ID % PhysicalVoiceCount);   // $e0e
            voice.Duration = 1;     // $e18
            voice.SequencePtr++;     // $e20
            return 1;
        }

        /// <summary>
        /// $e25: vcmd 1b - ノイズ無効
        /// </summary>
        private int NoiseOff(VoiceParams voice)
        {
            dsp.NoiseOn = dsp.NoiseOn.ClearFlag(voice.ID % PhysicalVoiceCount); // $e26
            voice.Duration = 1;     // $e18
            voice.SequencePtr++;     // $d20
            return 1;
        }

        /// <summary>
        /// $e35: vcmd 1c - 音量・ADSRプリセット登録(1)
        /// </summary>
        private int SetPreset1(VoiceParams voice) 
        {
            SetPreset(voice, 0);
            return 1;
        }

        /// <summary>
        /// $e39: vcmd 1d - 音量・ADSRプリセット登録(2)
        /// </summary>
        private int SetPreset2(VoiceParams voice)
        {
            SetPreset(voice, 1);
            return 1;
        }

        /// <summary>
        /// $e3d: vcmd 1e - 音量・ADSRプリセット登録(3)
        /// </summary>
        private int SetPreset3(VoiceParams voice)
        {
            SetPreset(voice, 2);
            return 1;
        }

        /// <summary>
        /// $e41: vcmd 1f - 音量・ADSRプリセット登録(4)
        /// </summary>
        private int SetPreset4(VoiceParams voice)
        {
            SetPreset(voice, 3);
            return 1;
        }

        /// <summary>
        /// $e43: vcmd 20 - 音量・ADSRプリセット登録(5)
        /// </summary>
        private int SetPreset5(VoiceParams voice)
        {
            SetPreset(voice, 4);
            return 1;
        }

        /// <summary>
        /// $e49: 音量・ADSRプリセット登録
        /// </summary>
        private void SetPreset(VoiceParams voice, int id) 
        {
            presets[id] =
                ((sbyte)voice.SequencePtr[1],    // $e49
                (sbyte)voice.SequencePtr[2],     // $e4e
                (ushort)((voice.SequencePtr[3] << 8) | voice.SequencePtr[4]));    // $e53
            voice.Duration = 1;         // $e5d
            voice.SequencePtr += 5;      // $e65
        }

        /// <summary>
        /// $e6b: vcmd 21 - 音量・ADSRプリセット読込(1)
        /// </summary>
        private int LoadPreset1(VoiceParams voice)
        {
            LoadPreset(voice, 0);
            return 1;
        }

        /// <summary>
        /// $e6f: vcmd 22 - 音量・ADSRプリセット読込(2)
        /// </summary>
        private int LoadPreset2(VoiceParams voice)
        {
            LoadPreset(voice, 1);
            return 1;
        }

        /// <summary>
        /// $e73: vcmd 23 - 音量・ADSRプリセット読込(3)
        /// </summary>
        private int LoadPreset3(VoiceParams voice)
        {
            LoadPreset(voice, 2);
            return 1;
        }

        /// <summary>
        /// $e77: vcmd 24 - 音量・ADSRプリセット読込(4)
        /// </summary>
        private int LoadPreset4(VoiceParams voice)
        {
            LoadPreset(voice, 3);
            return 1;
        }

        /// <summary>
        /// $e7b: vcmd 25 - 音量・ADSRプリセット読込(5)
        /// </summary>
        private int LoadPreset5(VoiceParams voice)
        {
            LoadPreset(voice, 4);
            return 1;
        }

        /// <summary>
        /// $e7d: 音量・ADSRプリセット適用
        /// </summary>
        /// <remarks>変更はDSPに直接書き込まれ、ARAMの各チャンネルのパラメータは変更されない</remarks>
        private void LoadPreset(VoiceParams voice, int id)
        {
            dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeL = presets[id].l;  // $e7f
            dsp.Voices[voice.ID % PhysicalVoiceCount].VolumeR = presets[id].r;  // $e88
            dsp.Voices[voice.ID % PhysicalVoiceCount].Adsr = presets[id].adsr;  // $e8e
            voice.Duration = 1; // $ace
            voice.SequencePtr++;
        }

        /// <summary>
        /// $ea2: vcmd 26 - ピッチベンド(下り)
        /// </summary>
        private int EnableSimplePitchBendDown(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],    // $eb3
                voice.SequencePtr[2],    // $eb9
                (byte)(voice.SequencePtr[3] << 1),   // $ec4
                -(sbyte)voice.SequencePtr[4],        // $ec9
                voice.SequencePtr[3]);   // $ebf
            voice.SequencePtr += 5;      // $ed1
            return 1;
        }

        /// <summary>
        /// $ed7: vcmd 27 - ピッチベンド(上り)
        /// </summary>
        private int EnableSimplePitchBendUp(VoiceParams voice)
        {
            InitPitchBend(voice,
                voice.SequencePtr[1],    // $ee8
                voice.SequencePtr[2],    // $eee
                (byte)(voice.SequencePtr[3] << 1),   // $ef9
                (sbyte)voice.SequencePtr[4],        // $efe
                voice.SequencePtr[3]);   // $ef4
            voice.SequencePtr += 5;      // $f03
            return 1;
        }

        private static void InitPitchBend(VoiceParams voice, byte delay, byte timeDelta, byte count, int pitchDelta, byte preBendCount)
        {
            voice.EffectFlags = voice.EffectFlags.SetFlag(0);   // $bd1, $c05, $ea3, $ed8
            voice.Duration = 1;                         // $bd9, $c0d, $eab, $ee0
            voice.PitchBendDelay = delay;               // $be3, $c17, $eb5, $eea
            voice.PitchBendTimeDelta = timeDelta;       // $be9, $c1d, $ebb, $ef0
            voice.PitchBendTotalCount = count;          // $bef, $c23, $ec5, $efa
            voice.PitchBendDelta = (sbyte)pitchDelta;   // $bf5, $c2c, $ece, $f00
            voice.PitchBendPreBendCount = preBendCount; // $bfb, $c32, $ec1, $ef6
        }

        /// <summary>
        /// $f09: vcmd 28 - ソースとチャンネル音量設定
        /// </summary>
        private int SetInstrumentAndVolume(VoiceParams voice) 
        {
            // 実際には$f09からvcmd 1とvcmd 2と同じ処理をするコードが直列に配置されている
            // ここではvcmd 1とvcmd 2を呼び出す形に簡略化。
            SetInstrument(voice);
            voice.SequencePtr--;     // vcmd 2 呼び出し調整用
            SetVolume(voice);       // ポインタは正しい位置(次のコマンド)を指している
            return 1;
        }

        /// <summary>
        /// $f48: vcmd 29 - フェードアウト
        /// </summary>
        private int FadeOut(VoiceParams voice)
        {
            voice.Duration = 1;     // $f48
            voice.SequencePtr++;
            fadeStep = *voice.SequencePtr;   // $f51
            voice.SequencePtr++;     // $f55
            return 1;
        }

        /// <summary>
        /// $f5b: vcmd 2a - タイマー0スケーリング設定
        /// </summary>
        private int SetTimer0(VoiceParams voice) 
        {
            voice.Duration = 1;     // $f5b
            voice.SequencePtr++;
            t0Target = *voice.SequencePtr;   // $f63
            voice.SequencePtr++;     // $67
            return 1;
        }

        /// <summary>
        /// $f6d: vcmd 2b - 16ビットデュレーション有効
        /// </summary>
        private int EnableLongDuration(VoiceParams voice) 
        {
            voice.UseLongDuration = true;   // $f70
            voice.Duration = 1;             // $f73
            voice.SequencePtr++;             // $f7a
            return 1;
        }

        /// <summary>
        /// $f7d: vcmd 2c - 16ビットデュレーション無効
        /// </summary>
        private int DisableLongDuration(VoiceParams voice)
        {
            voice.Duration = 1;             // $f7e
            voice.UseLongDuration = false;  // $f87
            voice.SequencePtr++;             // $f7a
            return 1;
        }

        /// <summary>
        /// $f8d: vcmd 2d - テーブルジャンプ
        /// </summary>
        private int TableJump(VoiceParams voice) 
        {
            voice.Duration = 1;     // $f8e
            voice.SequencePtr++;
            ushort address = ((ushort*)voice.SequencePtr)[jumpCondition];    // $f96
            voice.SequencePtr = voice.ID < PhysicalVoiceCount
                ? sequenceData + address - SequenceEntry
                : sfxData + address - SfxEntry;
            return 1;
        }

        /// <summary>
        /// $fa7: vcmd 2e - ジャンプインデックス設定
        /// </summary>
        private int SetIndex(VoiceParams voice) 
        {
            voice.Duration = 1;     // $fa8
            voice.SequencePtr++;
            jumpCondition = *voice.SequencePtr;  // $faf
            voice.SequencePtr++;     // $fb3
            return 1;
        }

        /// <summary>
        /// $fb9: vcmd 2f - ボリュームLFO有効
        /// </summary>
        private int EnableVolumeLfo(VoiceParams voice) 
        {
            voice.Duration = 1;     // $fc2
            voice.EffectFlags = voice.EffectFlags.SetFlag(2);       // $fba
            voice.SequencePtr++;
            voice.VolumeLfoLength = *voice.SequencePtr;      // $fca
            voice.SequencePtr++;
            voice.VolumeLfoRate = *voice.SequencePtr;        // $fcf
            voice.SequencePtr++;
            voice.VolumeLfoDepth=(sbyte)*voice.SequencePtr;  // $fd5
            voice.SequencePtr++;
            voice.VolumeLfoDelay=*voice.SequencePtr;         // $fdb
            voice.SequencePtr++;                             // $fed
            voice.VolumeLfoInitVolL = voice.VolumeL;        // $fe1
            voice.VolumeLfoInitVolR = voice.VolumeR;        // $fe7
            return 1;
        }

        /// <summary>
        /// $ff3: vcmd 30 - ボリュームLFO無効
        /// </summary>
        private int DisableVolumeLfo(VoiceParams voice) 
        {
            voice.EffectFlags = voice.EffectFlags.ClearFlag(2);     // $ff3
            voice.Duration = 1;     // $c44
            voice.SequencePtr++;
            return 1;
        }

        /// <summary>
        /// $1071: ドライバ初期化
        /// </summary>
        private void Init()
        {
            dsp.Flags = 0xe0;   // $1073 (リセット・ミュート・エコー禁止)
            dsp.EchoVolumeL = evolL = 0; // $107b
            dsp.EchoVolumeR = evolR = 0; // $1083
            dsp.KeyOn = 0;      // $108b
            dsp.KeyOff = 0xff;  // $1090
            dsp.PitchModOn = 0; // $1096
            dsp.NoiseOn = 0;    // $109b
            dsp.EchoOn = 0;     // $10a0
            dsp.EchoDelay = 4;  // $10a5
            dsp.EchoBufAddr = 0xdf; // $10ab
            dsp.Feedback = 0;   // $10b1

            // $10b6: エコー用リングバッファのゼロクリア
            // $df00-$feffの8KBを初期化

            dsp.MasterVolumeL = mvolL = 127;    // $10cd
            dsp.MasterVolumeR = mvolR = 127;    // $10da

            // $10e5:チャンネル初期化
            for (int i = 0; i < PhysicalVoiceCount; i++)
            {
                dsp.Voices[i].VolumeL = dsp.Voices[i].VolumeR = 127;   // $10e5
                dsp.Voices[i].Adsr = 0;         // $10f4
                dsp.Voices[i].Gain = 0xff;      // $1100
            }

            t0Target = 60;      // $110c
            dspFlags = 0x20;    // $1110
            fadeVol = 0;        // $111b
            fadeStep = 0;       // $111d
            noiseClock = 0;     // $111f

            // $1114
            for (int i = 0; i < PhysicalVoiceCount; i++)
                voices[i].Reset(sequenceData);  // $1123

            tempo = sequenceData[0x10];     // $115b
            sfxTempo = sequenceData[0x11];  // $1160
            tempoAccm = sfxTempoAccm = 0;   // $1168
            dsp.Flags = 0x20;   // $116c (準備完了; ミュート解除・エコー禁止)
        }

        /// <summary>
        /// $1173: SE再生
        /// </summary>
        private void PlaySfx(byte sfxID, byte voiceID)
        {
            voices[voiceID].IsSfxActive = true; // $1175
            dsp.NoiseOn = dsp.NoiseOn.ClearFlag(voiceID);   // $117a
            voiceID += 8;   // $1186    (SFX用の論理チャンネルID)

            VoiceParams voice = voices[voiceID];
            voice.ResetForSfx(sfxData, sfxID);
            dsp.EchoOn = dsp.EchoOn.ClearFlag(voiceID - 8); // $11d4
        }

        public class VoiceParams
        {
            public int ID { get; init; }
            public ushort Duration { get; set; }    // $3c+x(L), $2c+x(H)
            public byte* SequencePtr { get; set; }   // $4c+x(L), $5c+x(H)
            public sbyte Tuning { get; set; }       // $6c+x
            public ushort Pitch { get; set; }       // $8c+x(L), $7c+x(H)
            public byte PitchBendTotalCounter { get; set; }     // $9c+x
            public byte PitchLfoCounter { get; set; }           // $ac+x
            public byte PitchLfoDeltaTimeCounter { get; set; }  // $bc+x
            public byte PitchLfoDelayCounter { get; set; }      // $cc+x
            public byte PitchBendCurrentTimeDelta { get; set; } // $100+x
            public bool IsActive { get; set; }      // $110+x
            public ushort DefaultDuration { get; set; } // $120+x(L), $130+x(H)
            public sbyte Transpose { get; set; }    // $140+x
            public byte EffectFlags { get; set; }       // $150+x
            public byte PitchBendDelayCounter { get; set; }     // $160+x
            public sbyte PitchBendDelta { get; set; }           // $170+x
            public byte PitchBendPreBendCounter { get; set; }   // $180+x
            public bool UseLongDuration { get; set; }   // $190+x
            public bool IsSfxActive { get; set; }       // $1a0+x
            public byte PitchBendDelay { get; set; }            // $1b0+x
            public byte PitchBendTimeDelta { get; set; }        // $1c0+x
            public byte PitchBendTotalCount { get; set; }       // $1d0+x
            public byte PitchBendPreBendCount { get; set; }     // $1e0+x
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
            public Stack<(nuint ptr, byte count)> CallStack { get; set; } = []; // $dc+x(stack pointer), $3b4+y (H), $334+y (L), $434+y (repeat counter)

            /// <summary>
            /// $1123: チャンネル初期化(通常)
            /// </summary>
            public void Reset(byte* sequence)
            {
                Duration = 1;               // $1123
                IsActive = true;            // $1127
                SequencePtr = sequence + ((ushort*)sequence)[ID] - SequenceEntry;    // $112a
                CallStack.Clear();          // $1134
                UseLongDuration = false;    // $1138 
                DefaultDuration = 0;        // $113f
                EffectFlags = 0;                // $1145 
                Tuning = 0;                 // $1148
                Transpose = 0;              // $114a
                IsSfxActive = false;        // $114d
            }

            /// <summary>
            /// $118b: チャンネル初期化(効果音)
            /// </summary>
            public void ResetForSfx(byte* sfxData, byte sfxID)
            {
                CallStack.Clear();          // $118b
                IsActive = true;            // $1192
                DefaultDuration = 0;        // $1197
                UseLongDuration = false;    // $119f
                IsSfxActive = false;        // $11a2
                EffectFlags = 0;                // $11a5
                Transpose = 0;              // $11a8
                Tuning = 0;                 // $11ab
                Adsr = 0;                   // $11ad
                EchoOn = false;             // $11b3
                VolumeL = VolumeLfoInitVolL = 0x7f; // $11b8, $11be
                VolumeR = VolumeLfoInitVolR = 0x7f; // $11bb, $11c1

                SequencePtr = sfxData + ((ushort*)sfxData)[sfxID] - SfxEntry;    // $1173, $11c4
                Duration = 2;               // $119d, $11d0
            }
        }
    }
}