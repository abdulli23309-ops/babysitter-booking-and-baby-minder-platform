using System;
using System.Diagnostics;
using System.Threading;
using System.Web.Hosting;
using WebApplication2.Services.Implementations;

namespace WebApplication2.Infrastructure
{
    /// <summary>
    /// Background scheduler for Family Cry Alert Escalation.
    /// Runs every 5 seconds on ASP.NET Web API 2 using HostingEnvironment.RegisterObject (IRegisteredObject).
    /// Ensures due escalation stages advance automatically without requiring browser polling or API requests.
    /// </summary>
    public class FamilyEscalationScheduler : IRegisteredObject
    {
        private readonly Timer _timer;
        private readonly object _lock = new object();
        private bool _isProcessing;
        private bool _stopping;

        public FamilyEscalationScheduler()
        {
            HostingEnvironment.RegisterObject(this);
            // First tick at 3 seconds, subsequent ticks every 5 seconds
            _timer = new Timer(OnTimerTick, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
        }

        private void OnTimerTick(object state)
        {
            if (_stopping) return;

            lock (_lock)
            {
                if (_isProcessing) return;
                _isProcessing = true;
            }

            try
            {
                using (var service = new CryEscalationService())
                {
                    service.ProcessDueFamilyEscalations();
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyEscalationScheduler tick error: {0}", ex);
            }
            finally
            {
                lock (_lock)
                {
                    _isProcessing = false;
                }
            }
        }

        public void Stop(bool immediate)
        {
            _stopping = true;
            try
            {
                _timer?.Dispose();
            }
            catch { }

            HostingEnvironment.UnregisterObject(this);
        }
    }
}
