using System.Globalization;

namespace DbEvidence;

// PostgreSQL stores date as days and timestamp as microseconds from 2000-01-01.
// Npgsql exposes these raw integer representations, even outside DateTime's range.
internal static class PostgresTemporal {
    const long MicrosecondsPerDay=86_400_000_000;
    static readonly long EpochTicks=new DateTime(2000,1,1).Ticks;
    internal const string Format="yyyy-MM-ddTHH:mm:ss.fffffff";

    internal static bool TryDateTime(long raw,bool date,out DateTime value) {
        // Preserve the existing Npgsql default infinity conversion for saved snapshots.
        if(raw==(date?int.MinValue:long.MinValue)){value=DateTime.MinValue;return true;}
        if(raw==(date?int.MaxValue:long.MaxValue)){value=DateTime.MaxValue;return true;}
        long unit=date?TimeSpan.TicksPerDay:10L;
        if(raw>=-EpochTicks/unit&&raw<=(DateTime.MaxValue.Ticks-EpochTicks)/unit) {
            value=new DateTime(EpochTicks+raw*unit);return true;
        }
        value=default;return false;
    }

    internal static string Extended(long raw,bool date) {
        // Floor division, not truncation: timestamps before the epoch can include a time of day.
        long days=date?raw:raw/MicrosecondsPerDay;
        long time=date?0:raw%MicrosecondsPerDay;
        if(time<0){days--;time+=MicrosecondsPerDay;}
        // Convert to proleptic Gregorian civil date using 400-year eras, March-based.
        // 10957 days from Unix epoch to PostgreSQL epoch; 719468 days shift to March origin.
        long z=days+10957+719468;
        long era=(z>=0?z:z-146096)/146097;
        long dayOfEra=z-era*146097;
        long yearOfEra=(dayOfEra-dayOfEra/1460+dayOfEra/36524-dayOfEra/146096)/365;
        long year=yearOfEra+era*400;
        long dayOfYear=dayOfEra-(365*yearOfEra+yearOfEra/4-yearOfEra/100);
        long monthIndex=(5*dayOfYear+2)/153;
        long day=dayOfYear-(153*monthIndex+2)/5+1;
        long month=monthIndex+(monthIndex<10?3:-9);
        if(month<=2)year++;
        // Astronomical year 0 is 1 BC in PostgreSQL's civil convention.
        string eraSuffix=year<=0?" BC":"";
        long displayedYear=year<=0?1-year:year;
        long hour=time/3_600_000_000,minute=time/60_000_000%60,second=time/1_000_000%60;
        return string.Create(CultureInfo.InvariantCulture,$"{displayedYear:D4}-{month:D2}-{day:D2}T{hour:D2}:{minute:D2}:{second:D2}.{time%1_000_000:D6}0{eraSuffix}");
    }
}
