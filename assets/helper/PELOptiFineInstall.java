import java.io.File;
import java.io.PrintStream;
import java.lang.reflect.InvocationTargetException;
import java.nio.charset.StandardCharsets;
import java.util.Base64;

/** Java 8 compatible, UTF-8 safe bridge to OptiFine's headless installer. */
public final class PELOptiFineInstall {
    public static void main(String[] args) throws Exception {
        System.setOut(new PrintStream(System.out, true, "UTF-8"));
        System.setErr(new PrintStream(System.err, true, "UTF-8"));
        if (args.length != 2 || !"--root64".equals(args[0])) {
            System.err.println("Usage: PELOptiFineInstall --root64 <UTF-8 base64 game directory>");
            System.exit(2);
        }
        File root = new File(new String(Base64.getDecoder().decode(args[1]), StandardCharsets.UTF_8));
        if (!root.isDirectory()) {
            System.err.println("Game directory does not exist: " + root);
            System.exit(3);
        }
        try {
            Class.forName("optifine.Installer").getMethod("doInstall", File.class).invoke(null, root);
            System.out.println("PEL_OPTIFINE_OK");
        } catch (Throwable error) {
            Throwable cause = error instanceof InvocationTargetException ? error.getCause() : error;
            // OptiFine may show a success dialog after writing its files. The host
            // separately verifies that a valid installed profile was generated.
            if (cause instanceof java.awt.HeadlessException) {
                System.out.println("PEL_OPTIFINE_HEADLESS_COMPLETED");
                return;
            }
            cause.printStackTrace(System.err);
            System.exit(4);
        }
    }
}
