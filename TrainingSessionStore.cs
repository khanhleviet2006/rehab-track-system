using System;
using System.Data;
using System.Data.SqlClient;
using System.Threading.Tasks;

namespace AngleMonitorWPF
{
    internal static class TrainingSessionStore
    {
        // A completed session is inserted once. Reconnect and short/empty
        // attempts do not leave open rows in TrainingSessions.
        public static async Task InsertCompletedSessionAsync(Func<SqlConnection> connect, int patientId, DateTime start, DateTime end,
            int reps, double peakRom, double avgRom, string chartDataJson)
        {
            if (patientId <= 0) throw new InvalidOperationException("Chưa chọn bệnh nhân.");
            using (var conn = connect())
            using (var cmd = new SqlCommand(@"INSERT dbo.TrainingSessions
                (UserId,StartTime,EndTime,TotalReps,PeakROM,AvgROM,ChartDataJson)
                SELECT @patient,@start,@end,@reps,@peak,@average,@json
                WHERE NOT EXISTS(SELECT 1 FROM dbo.TrainingSessions WITH(UPDLOCK,HOLDLOCK)
                    WHERE UserId=@patient AND StartTime=@start AND EndTime=@end
                    AND TotalReps=@reps AND PeakROM=@peak AND AvgROM=@average AND ChartDataJson=@json)", conn))
            {
                cmd.Parameters.Add("@patient", SqlDbType.Int).Value = patientId;
                cmd.Parameters.Add("@start", SqlDbType.DateTime).Value = start;
                cmd.Parameters.Add("@end", SqlDbType.DateTime).Value = end;
                cmd.Parameters.Add("@reps", SqlDbType.Int).Value = reps;
                cmd.Parameters.Add("@peak", SqlDbType.Float).Value = peakRom;
                cmd.Parameters.Add("@average", SqlDbType.Float).Value = avgRom;
                cmd.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = chartDataJson;
                await conn.OpenAsync().ConfigureAwait(false);
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }
}
