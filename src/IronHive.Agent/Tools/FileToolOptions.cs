namespace IronHive.Agent.Tools;

/// <summary>
/// What a host decides about the built-in file tools: where they may reach, and what runs around a write.
/// </summary>
public sealed record FileToolOptions
{
    /// <summary>
    /// The directories the file tools (<c>ReadFile</c>, <c>WriteFile</c>, <c>ListDirectory</c>,
    /// <c>GlobFiles</c>, <c>GrepFiles</c>) may touch. Empty — the default — means no boundary: absolute
    /// paths and <c>..</c> resolve wherever they point, which is what an agent working across a machine
    /// needs. With one or more roots, a path that resolves outside all of them is refused, and the tool
    /// tells the model why instead of returning content.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A relative root is resolved against the working directory. The working directory itself is
    /// <b>not</b> a boundary — it is only where relative paths start — so a host that wants the agent
    /// confined to it lists it here.
    /// </para>
    /// <para>
    /// Symbolic links and junctions are followed: a path has to be under a root as written and also where it leads, so a
    /// link inside a root that points out of all of them is refused. The check is made before the file is opened, so a
    /// link changed in between is not seen, and a hard link is an ordinary file to it. <c>ExecuteCommand</c> is a shell,
    /// which no path check confines. A host that needs those closed has to withhold the shell tool and control what the
    /// roots contain.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> AllowedRoots { get; init; } = [];

    /// <summary>
    /// What the tools that look around - <c>ListDirectory</c>, <c>GlobFiles</c> and <c>GrepFiles</c> - may show, and whose
    /// content <c>GrepFiles</c> may return. <see langword="null"/> - the default - hides nothing and searches everything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The permission rules judge a call by the path it is pointed at, not by what lies under it: a search from the working
    /// directory is allowed even when a rule denies reading one folder in it, or asks before reading one file in it. A host
    /// that keeps such rules passes <see cref="Permissions.PermissionEvaluatorExtensions.ToReadRules"/> of the same evaluator
    /// here: what the rules refuse for <c>ReadFile</c> is left out of what the tools list and search, and a search does not
    /// return lines of a file that <c>ReadFile</c> would ask a person about.
    /// </para>
    /// <para>
    /// <c>ReadFile</c>, <c>WriteFile</c>, <c>EditFile</c>, <c>DeleteFile</c> and <c>MoveFile</c> take a path from the model
    /// and are judged on it by the permission rules before they run, so they do not use these rules.
    /// </para>
    /// <para>
    /// A file reached through a link is judged by the link's path and by where it leads, as the permission rules judge
    /// it for <c>ReadFile</c> and as <see cref="AllowedRoots"/> checks it: a search asks these rules about both, and
    /// without them does not read a file that a link takes out of the folder searched. With or without them, a recursive
    /// <c>ListDirectory</c>, a <c>GlobFiles</c> and a <c>GrepFiles</c> do not enter a link to a directory below the folder
    /// they start in (a link back up the tree would never end).
    /// </para>
    /// </remarks>
    public FileReadRules? ReadRules { get; init; }

    /// <summary>
    /// Whether the model in use can be shown an image as a tool's result; asked at each <c>ReadFile</c> of an image (PNG, JPEG, GIF
    /// or WebP). When it answers <see langword="true"/>, the image itself is the result. Otherwise - and by default - the call fails
    /// and says that the file is an image. The host knows the answer: the provider has to carry images in tool results, and the
    /// model has to read them.
    /// </summary>
    public Func<bool>? ReadsImages { get; init; }

    /// <summary>
    /// Runs around every <c>WriteFile</c>; <see langword="null"/> for none.
    /// </summary>
    public IFileWriteInterceptor? WriteInterceptor { get; init; }
}
