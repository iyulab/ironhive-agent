namespace IronHive.DeepResearch.Options;

/// <summary>
/// 딥리서치 설정 옵션
/// </summary>
public class DeepResearchOptions
{
    /// <summary>
    /// 기본 검색 프로바이더
    /// </summary>
    public string DefaultSearchProvider { get; set; } = "tavily";

    /// <summary>
    /// 검색 API 키들
    /// </summary>
    public Dictionary<string, string> SearchApiKeys { get; set; } = new();

    /// <summary>
    /// 충분성 임계값 (0-1, 기본 0.8)
    /// </summary>
    public decimal SufficiencyThreshold { get; set; } = 0.8m;

    /// <summary>
    /// 병렬 검색 최대 수
    /// </summary>
    public int MaxParallelSearches { get; set; } = 5;

    /// <summary>
    /// 병렬 콘텐츠 추출 최대 수
    /// </summary>
    public int MaxParallelExtractions { get; set; } = 10;

    /// <summary>
    /// HTTP 요청 타임아웃
    /// </summary>
    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often a failed search query, and a page that answers with a passing failure (5xx, 408, 429, no connection), is tried
    /// again. 0 tries once.
    /// </summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Whether pages are read from public internet addresses only (default <c>true</c>). Search results decide which addresses
    /// the research opens, so loopback, private and link-local (cloud metadata) addresses are refused, also when a name
    /// resolves to one or a page redirects to one. The check needs a direct connection: while it is on, no proxy is used to
    /// read pages, so an app that reaches the internet through a proxy sets this to <c>false</c>.
    /// With <see cref="UseWebFluxPackage"/>, <c>true</c> turns on <c>WebFluxConfiguration.Http.PublicAddressesOnly</c>, which
    /// holds for every use of WebFlux in the app; <c>false</c> leaves that setting as the app made it.
    /// </summary>
    public bool PublicAddressesOnly { get; set; } = true;

    /// <summary>
    /// WebFlux 패키지 기반 콘텐츠 추출 사용 여부
    /// true: WebFlux의 ICrawler + IContentExtractor 사용 (고급 기능)
    /// false: 기본 HttpClient + ContentProcessor 사용 (경량)
    /// </summary>
    public bool UseWebFluxPackage { get; set; }

    /// <summary>
    /// 보고서 생성 전 필요한 최소 소스 수
    /// 이 수 이상의 소스를 얻을 때까지 검색을 계속 시도
    /// </summary>
    public int MinSourcesBeforeReport { get; set; } = 1;

    /// <summary>
    /// 검색 결과 없을 때 재시도 대기 시간 (봇 보호 우회용)
    /// </summary>
    public TimeSpan RetryDelayOnNoResults { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 소스 없이 최대 재시도 횟수 (반복당)
    /// </summary>
    public int MaxSearchRetriesPerIteration { get; set; } = 3;
}
