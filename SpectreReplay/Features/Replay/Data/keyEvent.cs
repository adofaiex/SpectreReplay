namespace SpectreReplay.Features.Replay;

public class KeyEvent
{
    public ushort KeyCode;

    public bool IsPressed;

    public double SongPosition;

    // 旧回放的事件可能比前一键早。调度要等前一键，异步注入仍按采集时刻换算 tick。
    // 只在副本的时间被校正时赋值，容器仍只存 SongPosition。
    internal double? RecordedSongPosition;
}
