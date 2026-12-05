namespace ArcGISResourceProxy;

/// <summary>Leaky-bucket counter per serverUrl and client IP, as in proxy.ashx.</summary>
sealed class RateMeter(int rateLimit, int rateLimitPeriod)
{
	readonly double _rate = (double)rateLimit / rateLimitPeriod / 60; //internal rate is stored in requests per second
	double _count;
	DateTime _lastUpdate = DateTime.Now;

	//called when rate-limited endpoint is invoked
	public bool Click()
	{
		var ts = DateTime.Now - _lastUpdate;
		_lastUpdate = DateTime.Now;
		//assuming uniform distribution of requests over time,
		//reducing the counter according to # of seconds passed since last invocation
		_count = Math.Max(0, _count - ts.TotalSeconds * _rate);
		if (_count > rateLimit) return false;
		_count++; //good to proceed
		return true;
	}

	public bool CanBeCleaned() => _count - (DateTime.Now - _lastUpdate).TotalSeconds * _rate <= 0;
}
